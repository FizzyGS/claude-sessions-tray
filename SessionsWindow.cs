// SessionsWindow: the card in the bottom right corner. It only draws and passes on clicks;
// Sessions.cs decides what happens. CardForm is copied from ChargeCard.cs (Fast Charge), the row
// painting and keyboard handling follow Row in BudsWindow.cs.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Shared look of every card: dark, no border, draggable, rounded on Windows 11.
class CardForm : Form
{
    public static readonly Color Card = Color.FromArgb(0x1F, 0x1E, 0x1C), Ink = Color.FromArgb(0xF3, 0xF1, 0xEC), Quiet = Color.FromArgb(0xA9, 0xA6, 0x9F),
        Faint = Color.FromArgb(0x6E, 0x6B, 0x66), Track = Color.FromArgb(0x3A, 0x38, 0x35), Hover = Color.FromArgb(0x4A, 0x48, 0x44), Low = Color.FromArgb(0xFF, 0x7A, 0x3D);

    public readonly float Zoom;
    Point grab;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public CardForm(string name)
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) Zoom = g.DpiX / 96f;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false;
        BackColor = Card; ForeColor = Ink; Text = name; KeyPreview = true; DoubleBuffered = true;
        Font = new Font("Segoe UI", 13 * Zoom, GraphicsUnit.Pixel);
        Drag(this);
    }

    public int S(double v) { return (int)Math.Round(v * Zoom); }

    public Label NewLabel(string text, Color color)
    {
        var l = new Label { Text = text, ForeColor = color, UseMnemonic = false };
        Drag(l); Controls.Add(l);
        return l;
    }

    public Button NewButton(string text, Color back)
    {
        var b = new Button { Text = text, BackColor = back, ForeColor = Ink, FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand };
        b.FlatAppearance.BorderSize = 0; b.FlatAppearance.MouseOverBackColor = Hover; b.FlatAppearance.MouseDownBackColor = Track;
        Controls.Add(b);
        return b;
    }

    // Round icon button (close X) that draws itself.
    public Button NewIconButton(string accessibleName, Action<Graphics, Button> draw)
    {
        var b = NewButton("", Card); b.AccessibleName = accessibleName;
        b.Paint += (s, e) => { e.Graphics.SmoothingMode = SmoothingMode.AntiAlias; draw(e.Graphics, b); };
        return b;
    }

    public void DrawX(Graphics g, Button b)
    {
        float a = 4.5f * Zoom, x = b.Width / 2f, y = b.Height / 2f;
        using (var pen = new Pen(Quiet, 1.4f * Zoom)) { g.DrawLine(pen, x - a, y - a, x + a, y + a); g.DrawLine(pen, x + a, y - a, x - a, y + a); }
    }

    public void Drag(Control c)
    {
        c.MouseDown += (s, e) => grab = e.Location;
        c.MouseMove += (s, e) => { if (e.Button == MouseButtons.Left) Location = new Point(Left + e.X - grab.X, Top + e.Y - grab.Y); };
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams { get { var p = base.CreateParams; p.ExStyle |= 0x88; return p; } }   // topmost, not in the taskbar

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2;   // Windows 11 rounded corners; older Windows ignores this
        DwmSetWindowAttribute(Handle, 33, ref round, 4);
    }
}

// Opens a session in Claude, or at least brings Claude to the front.
static class Launcher
{
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);

    public static void Open(SessionInfo s)
    {
        if (s == null) return;
        if (s.HostId != null && s.HostId.StartsWith("local_"))
        {
            try { Process.Start(new ProcessStartInfo("claude://code/continue?session=" + s.HostId) { UseShellExecute = true }); return; }
            catch { }
        }
        BringClaude();
    }

    public static void BringClaude()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("Claude"))
            {
                if (p.MainWindowHandle == IntPtr.Zero) continue;
                if (IsIconic(p.MainWindowHandle)) ShowWindow(p.MainWindowHandle, 9);
                SetForegroundWindow(p.MainWindowHandle);
                return;
            }
        }
        catch { }
    }

    public static void OpenFolder(string cwd)
    {
        try { if (!string.IsNullOrEmpty(cwd) && Directory.Exists(cwd)) Process.Start(new ProcessStartInfo("explorer.exe", "\"" + cwd + "\"") { UseShellExecute = false }); }
        catch { }
    }

    public static string Ago(DateTime since)
    {
        if (since == DateTime.MinValue) return "";
        double s = (DateTime.Now - since).TotalSeconds;
        if (s < 0) s = 0;
        if (s < 60) return (int)s + " s";
        if (s < 3600) return (int)(s / 60) + " min";
        if (s < 86400) { int h = (int)(s / 3600), m = (int)(s % 3600 / 60); return m == 0 || h >= 10 ? h + " h" : h + " h " + m + " min"; }
        return (int)(s / 86400) + " d";
    }

    public static string Reason(SessionInfo s)
    {
        string w = s.WaitingFor;
        if (string.IsNullOrEmpty(w)) return "Needs you";
        if (w.Equals("permission prompt", StringComparison.OrdinalIgnoreCase)) return "Waiting for permission";
        return w;   // unknown reasons are shown as written
    }
}

class ListItem
{
    public bool Header; public string Text, Note; public int Count; public Color Color; public bool Collapsible, Collapsed;
    public SessionInfo Session;
    public string Signature() { return Header ? "H" + Text + Count + Note + Collapsed : "S" + Session.Key + Session.Title + Session.Project + Session.Kind + Session.WaitingFor + Session.Raw; }
}

// The whole list in one control: section headers and session rows, scrolled by the wheel or the arrow keys.
class SessionList : Control
{
    public event Action<SessionInfo> Opened;
    public event Action<SessionInfo, Point> ContextRequested;
    public event Action ParkedToggled;

    public float Scaling = 1;
    List<ListItem> items = new List<ListItem>();
    int[] tops = new int[0];
    int total, scroll, hover = -1, selected = -1;
    string signature = "";

    public SessionList()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.Selectable, true);
        TabStop = true; AccessibleName = "Sessions"; AccessibleRole = AccessibleRole.List;
    }

    int HeaderH { get { return (int)(30 * Scaling); } }
    int RowH { get { return (int)(46 * Scaling); } }
    int Height_(ListItem i) { return i.Header ? HeaderH : RowH; }

    public int ContentHeight { get { return total; } }

    // Returns true when the list changed shape (the window may need a new height).
    public bool SetItems(List<ListItem> list)
    {
        string sig = "";
        foreach (var i in list) sig += i.Signature() + "|";
        if (sig == signature) return false;   // nothing changed: keep hover, selection and scroll
        string selKey = selected >= 0 && selected < items.Count && items[selected].Session != null ? items[selected].Session.Key : null;
        items = list; signature = sig;
        tops = new int[items.Count]; total = 0;
        for (int i = 0; i < items.Count; i++) { tops[i] = total; total += Height_(items[i]); }
        selected = -1;
        if (selKey != null) for (int i = 0; i < items.Count; i++) if (items[i].Session != null && items[i].Session.Key == selKey) selected = i;
        hover = -1;
        ClampScroll();
        Invalidate();
        return true;
    }

    void ClampScroll() { scroll = Math.Max(0, Math.Min(scroll, Math.Max(0, total - Height))); }

    protected override void OnResize(EventArgs e) { base.OnResize(e); ClampScroll(); Invalidate(); }

    int HitTest(int y)
    {
        y += scroll;
        for (int i = 0; i < items.Count; i++) if (y >= tops[i] && y < tops[i] + Height_(items[i])) return i;
        return -1;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int h = HitTest(e.Y);
        if (h != hover) { hover = h; Cursor = h >= 0 && (items[h].Session != null || items[h].Collapsible) ? Cursors.Hand : Cursors.Default; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = -1; Invalidate(); }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        scroll -= e.Delta / 120 * (int)(46 * Scaling); ClampScroll();
        hover = HitTest(PointToClient(Cursor.Position).Y);
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        int h = HitTest(e.Y);
        if (h < 0) return;
        var item = items[h];
        if (item.Header) { if (e.Button == MouseButtons.Left && item.Collapsible && ParkedToggled != null) ParkedToggled(); return; }
        selected = h; Invalidate();
        if (e.Button == MouseButtons.Left && Opened != null) Opened(item.Session);
        else if (e.Button == MouseButtons.Right && ContextRequested != null) ContextRequested(item.Session, e.Location);
    }

    protected override bool IsInputKey(Keys key)
    {
        return key == Keys.Up || key == Keys.Down || key == Keys.Home || key == Keys.End || key == Keys.PageUp || key == Keys.PageDown || base.IsInputKey(key);
    }

    void Step(int dir)
    {
        int i = selected;
        do { i += dir; } while (i >= 0 && i < items.Count && items[i].Session == null && !items[i].Collapsible);
        if (i < 0 || i >= items.Count) return;
        selected = i;
        if (tops[i] < scroll) scroll = tops[i];
        else if (tops[i] + Height_(items[i]) > scroll + Height) scroll = tops[i] + Height_(items[i]) - Height;
        ClampScroll(); Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Down) Step(1);
        else if (e.KeyCode == Keys.Up) Step(-1);
        else if (e.KeyCode == Keys.Home) { selected = -1; scroll = 0; Step(1); }
        else if (e.KeyCode == Keys.End) { selected = items.Count; Step(-1); }
        else if (e.KeyCode == Keys.PageDown) { scroll += Height; ClampScroll(); Invalidate(); }
        else if (e.KeyCode == Keys.PageUp) { scroll -= Height; ClampScroll(); Invalidate(); }
        else if ((e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space) && selected >= 0 && selected < items.Count)
        {
            var item = items[selected];
            if (item.Session != null && Opened != null) Opened(item.Session);
            else if (item.Collapsible && ParkedToggled != null) ParkedToggled();
        }
        else if ((e.KeyCode == Keys.Apps || (e.KeyCode == Keys.F10 && e.Shift)) && selected >= 0 && selected < items.Count && items[selected].Session != null && ContextRequested != null)
            ContextRequested(items[selected].Session, new Point(Width / 2, tops[selected] - scroll + RowH / 2));
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(CardForm.Card);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        const TextFormatFlags Line = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        int pad = (int)(8 * Scaling), right = Width - pad - (total > Height ? (int)(8 * Scaling) : 0);
        using (var small = new Font(Font.FontFamily, Font.Size * 12f / 13f, GraphicsUnit.Pixel))
        using (var semi = new Font("Segoe UI Semibold", 12 * Scaling, GraphicsUnit.Pixel))
        {
            if (items.Count == 0)
                TextRenderer.DrawText(g, "No Claude sessions found", Font, new Rectangle(pad, 0, Width - 2 * pad, (int)(40 * Scaling)), CardForm.Faint, Line);
            for (int i = 0; i < items.Count; i++)
            {
                int top = tops[i] - scroll, h = Height_(items[i]);
                if (top + h < 0 || top > Height) continue;
                var item = items[i];
                if (item.Header)
                {
                    string head = item.Text + (item.Count > 0 ? "  " + item.Count : "");
                    int tx = pad;
                    if (item.Collapsible)
                    {
                        float a = 3.2f * Scaling, cx = pad + a + 1, cy = top + h / 2f + 2 * Scaling;
                        using (var pen = new Pen(item.Color, 1.4f * Scaling))
                            if (item.Collapsed) g.DrawLines(pen, new[] { new PointF(cx - a / 2, cy - a), new PointF(cx + a / 2, cy), new PointF(cx - a / 2, cy + a) });
                            else g.DrawLines(pen, new[] { new PointF(cx - a, cy - a / 2), new PointF(cx, cy + a / 2), new PointF(cx + a, cy - a / 2) });
                        tx += (int)(16 * Scaling);
                    }
                    TextRenderer.DrawText(g, head, semi, new Rectangle(tx, top + (int)(6 * Scaling), right - tx, h - (int)(6 * Scaling)), item.Color, Line);
                    if (!string.IsNullOrEmpty(item.Note))
                        TextRenderer.DrawText(g, item.Note, small, new Rectangle(tx, top + (int)(6 * Scaling), right - tx, h - (int)(6 * Scaling)), CardForm.Faint, Line | TextFormatFlags.Right);
                    continue;
                }
                var s = item.Session;
                bool marked = i == hover || (i == selected && Focused && ShowFocusCues);
                if (marked) using (var fill = new SolidBrush(CardForm.Track)) g.FillRectangle(fill, 0, top, Width, h);
                bool needs = s.Kind == Kind.Needs, parked = s.Kind == Kind.Parked;
                if (needs) using (var bar = new SolidBrush(CardForm.Low)) g.FillRectangle(bar, 0, top + (int)(8 * Scaling), (int)(3 * Scaling), h - (int)(16 * Scaling));
                string time = Launcher.Ago(s.Since);
                int timeW = TextRenderer.MeasureText(g, time, small, new Size(1000, 100), TextFormatFlags.NoPadding).Width;
                int line1 = top + (int)(5 * Scaling), lh = (int)(19 * Scaling);
                TextRenderer.DrawText(g, s.Title, Font, new Rectangle(pad, line1, right - pad - timeW - (int)(10 * Scaling), lh), parked ? CardForm.Quiet : CardForm.Ink, Line);
                TextRenderer.DrawText(g, time, small, new Rectangle(right - timeW - 2, line1, timeW + 2, lh), needs ? CardForm.Low : CardForm.Quiet, Line | TextFormatFlags.Right);
                int line2 = line1 + lh;
                string tag = s.Project ?? "";
                TextRenderer.DrawText(g, needs ? tag + "  ·  " + Launcher.Reason(s) : tag, small, new Rectangle(pad, line2, right - pad, (int)(17 * Scaling)), CardForm.Faint, Line);
                if (needs)   // the reason in orange, drawn over the grey one
                {
                    int tagW = TextRenderer.MeasureText(g, tag + "  ·  ", small, new Size(1000, 100), TextFormatFlags.NoPadding).Width;
                    using (var back = new SolidBrush(marked ? CardForm.Track : CardForm.Card)) g.FillRectangle(back, pad + tagW - 1, line2, right - pad - tagW + 1, (int)(17 * Scaling));
                    TextRenderer.DrawText(g, Launcher.Reason(s), small, new Rectangle(pad + tagW, line2, right - pad - tagW, (int)(17 * Scaling)), CardForm.Low, Line);
                }
            }
        }
        if (total > Height && Height > 0)   // thin scroll bar
        {
            float barH = Math.Max(24 * Scaling, Height * (float)Height / total), barY = (Height - barH) * scroll / Math.Max(1, total - Height);
            using (var fill = new SolidBrush(CardForm.Track)) g.FillRectangle(fill, Width - 4 * Scaling, barY, 3 * Scaling, barH);
        }
    }
}

class SessionsWindow : CardForm
{
    public event Action<SessionInfo> OpenRequested;
    public event Action<SessionInfo, string> ProjectChosen;   // null name = back to the default
    public event Action ParkedToggled;
    public bool Quitting;   // otherwise closing only hides the card; the tray icon stays

    readonly Label title, summary;
    readonly Button close;
    readonly SessionList list = new SessionList();
    Projects projects;
    ContextMenu openMenu;
    bool placed;
    int listH;

    public SessionsWindow(Projects projects) : base("Claude Sessions")
    {
        this.projects = projects;
        title = NewLabel("Claude Sessions", Ink); title.Font = new Font("Segoe UI Semibold", 16 * Zoom, GraphicsUnit.Pixel);
        summary = NewLabel("", Quiet); summary.AutoEllipsis = true;
        close = NewIconButton("Hide to tray", DrawX); close.Click += (s, e) => Close();
        list.Scaling = Zoom; list.Font = Font; Controls.Add(list);
        list.Opened += s => { if (OpenRequested != null) OpenRequested(s); };
        list.ContextRequested += ShowMenu;
        list.ParkedToggled += () => { if (ParkedToggled != null) ParkedToggled(); };
        KeyDown += (s, e) => { if (e.KeyCode == Keys.Escape) Close(); };
        Arrange();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (Quitting || e.CloseReason == CloseReason.WindowsShutDown) return;
        e.Cancel = true;
        Hide();
    }

    int ListTop { get { return S(14 + 25 + 24); } }

    void Arrange()
    {
        SuspendLayout();
        int pad = S(20), width = S(368), inner = width - 2 * pad;
        close.SetBounds(width - pad - S(24), S(12), S(32), S(32));
        title.SetBounds(pad - S(3), S(14), inner - S(36), S(24));
        summary.SetBounds(pad - S(3), S(14 + 25), inner - S(30), S(20));
        var area = Screen.PrimaryScreen.WorkingArea;
        int most = area.Height - S(40) - ListTop - S(14);   // the card never grows past the screen
        listH = Math.Max(S(46), Math.Min(list.ContentHeight, most));
        list.SetBounds(pad - S(8), ListTop, inner + S(16), listH);
        int height = ListTop + listH + S(14);
        if (placed) SetBounds(Left, Math.Max(area.Top, Bottom - height), width, height);   // grow upwards, also after being dragged
        else
        {
            SetBounds(area.Right - width - S(20), area.Bottom - height - S(20), width, height);
            placed = true;
        }
        ResumeLayout();
    }

    public void SetData(string summaryText, List<ListItem> items)
    {
        if (summary.Text != summaryText) summary.Text = summaryText;
        bool changed = list.SetItems(items);
        if (changed) Arrange();
    }

    public void Tick() { if (Visible) list.Invalidate(); }   // the times in each row

    public void Raise()
    {
        if (!Visible) Show();
        TopMost = true;
    }

    void ShowMenu(SessionInfo s, Point at)
    {
        if (openMenu != null) openMenu.Dispose();   // Windows delivers the choice after Show returns, so a menu is only thrown away when the next one opens
        var project = new MenuItem("Set project");
        string current = projects.Explicit(s.HostId ?? s.Key);
        foreach (var name in projects.Names)
        {
            string n = name;
            project.MenuItems.Add(new MenuItem(n, (a, b) => { if (ProjectChosen != null) ProjectChosen(s, n); }) { Checked = n == current });
        }
        if (project.MenuItems.Count > 0) project.MenuItems.Add(new MenuItem("-"));
        project.MenuItems.Add(new MenuItem("New project...", (a, b) =>
        {
            string name = NamePrompt.Ask(this, "New project", "Project name");
            if (!string.IsNullOrEmpty(name) && ProjectChosen != null) ProjectChosen(s, name);
        }));
        if (current != null) project.MenuItems.Add(new MenuItem("Back to default", (a, b) => { if (ProjectChosen != null) ProjectChosen(s, null); }));
        var folder = new MenuItem("Open folder", (a, b) => Launcher.OpenFolder(s.Cwd)) { Enabled = !string.IsNullOrEmpty(s.Cwd) && Directory.Exists(s.Cwd) };
        var open = new MenuItem("Open in Claude", (a, b) => { if (OpenRequested != null) OpenRequested(s); }) { DefaultItem = true };
        openMenu = new ContextMenu(new[] { open, project, folder });
        openMenu.Show(list, at);
    }
}

// A tiny dark box to type a project name.
class NamePrompt : Form
{
    public static string Ask(IWin32Window owner, string title, string label)
    {
        using (var f = new NamePrompt(title, label)) return f.ShowDialog(owner) == DialogResult.OK ? f.box.Text.Trim() : null;
    }

    readonly TextBox box = new TextBox();

    NamePrompt(string title, string label)
    {
        float z; using (var g = Graphics.FromHwnd(IntPtr.Zero)) z = g.DpiX / 96f;
        Func<double, int> S = v => (int)Math.Round(v * z);
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.CenterScreen; ShowInTaskbar = false; TopMost = true;
        BackColor = CardForm.Card; ForeColor = CardForm.Ink; Text = title; KeyPreview = true;
        Font = new Font("Segoe UI", 13 * z, GraphicsUnit.Pixel);
        ClientSize = new Size(S(300), S(120));
        Paint += (s, e) => { using (var pen = new Pen(CardForm.Track)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1); };
        var l = new Label { Text = label, ForeColor = CardForm.Quiet, Location = new Point(S(16), S(14)), Size = new Size(S(268), S(20)) };
        box.SetBounds(S(16), S(38), S(268), S(26)); box.BackColor = CardForm.Track; box.ForeColor = CardForm.Ink; box.BorderStyle = BorderStyle.FixedSingle; box.MaxLength = 40;
        var ok = new Button { Text = "Save", BackColor = CardForm.Track, ForeColor = CardForm.Ink, FlatStyle = FlatStyle.Flat, DialogResult = DialogResult.OK, Bounds = new Rectangle(S(16), S(76), S(130), S(30)) };
        var no = new Button { Text = "Cancel", BackColor = CardForm.Card, ForeColor = CardForm.Quiet, FlatStyle = FlatStyle.Flat, DialogResult = DialogResult.Cancel, Bounds = new Rectangle(S(154), S(76), S(130), S(30)) };
        ok.FlatAppearance.BorderSize = 0; no.FlatAppearance.BorderSize = 0;
        Controls.AddRange(new Control[] { l, box, ok, no });
        AcceptButton = ok; CancelButton = no;
        Shown += (s, e) => { Activate(); box.Focus(); };
    }
}
