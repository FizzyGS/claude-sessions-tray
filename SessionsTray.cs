// SessionsTray: the icon next to the clock, same ring and dot as the Buds and Fast Charge icons.
//   orange ring with a count   something needs you
//   partial ring               something is working
//   faint ring and dot         quiet
// Redrawn only when something changes. Icon drawing, LightTaskbar and Start with Windows follow BudsTray.cs.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

class SessionsTray : IDisposable
{
    public event Action Clicked, MuteToggled, QuitClicked;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string StartName = "ClaudeSessions";
    readonly NotifyIcon icon = new NotifyIcon();
    readonly string startCommand;
    readonly Func<bool> isMuted;
    string drawn;

    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr icon);

    public SessionsTray(Func<bool> isMuted)
    {
        this.isMuted = isMuted;
        startCommand = "\"" + Application.ExecutablePath + "\" /tray";
        var show = new MenuItem("Show", (s, e) => Raise(Clicked)) { DefaultItem = true };
        var mute = new MenuItem("Mute alerts", (s, e) => Raise(MuteToggled));
        var start = new MenuItem("Start with Windows", (s, e) => ToggleStart());
        var quit = new MenuItem("Quit", (s, e) => Raise(QuitClicked));
        var menu = new ContextMenu(new[] { show, mute, start, new MenuItem("-"), quit });
        menu.Popup += (s, e) => { mute.Checked = this.isMuted(); start.Checked = StartsWithWindows(); };
        icon.ContextMenu = menu;
        icon.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) Raise(Clicked); };
        Update(0, 0, "Claude Sessions");
        icon.Visible = true;
    }

    static void Raise(Action a) { if (a != null) a(); }

    bool StartsWithWindows()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKey)) return key != null && (key.GetValue(StartName) as string) == startCommand;
    }

    void ToggleStart()
    {
        bool on = StartsWithWindows();
        using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
            if (on) key.DeleteValue(StartName, false); else key.SetValue(StartName, startCommand);
    }

    static bool LightTaskbar()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            return key != null && (key.GetValue("SystemUsesLightTheme") as int?) == 1;
    }

    public void Update(int needs, int working, string tip)
    {
        bool light = LightTaskbar();
        string state = needs + "/" + (working > 0) + "/" + light;
        string text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // Windows allows 63 characters
        if (icon.Text != text) icon.Text = text;
        if (state == drawn) return;
        drawn = state;
        var old = icon.Icon;
        icon.Icon = Draw(needs, working > 0, light);
        if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
    }

    static Icon Draw(int needs, bool working, bool light)
    {
        int size = SystemInformation.SmallIconSize.Width;
        Color ink = light ? Color.FromArgb(0x1F, 0x1E, 0x1C) : Color.FromArgb(0xF3, 0xF1, 0xEC);
        if (needs > 0) ink = light ? Color.FromArgb(0xC8, 0x47, 0x0E) : Color.FromArgb(0xFF, 0x7A, 0x3D);
        using (var bitmap = new Bitmap(size, size))
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            float stroke = size / 7f, dot = size * 0.36f;
            var ring = new RectangleF(stroke / 2, stroke / 2, size - stroke - 0.5f, size - stroke - 0.5f);
            bool quiet = needs == 0 && !working;
            using (var faint = new Pen(Color.FromArgb(light ? 90 : 150, ink), stroke)) g.DrawEllipse(faint, ring);
            if (needs > 0) using (var full = new Pen(ink, stroke)) g.DrawEllipse(full, ring);
            else if (working) using (var part = new Pen(ink, stroke)) g.DrawArc(part, ring, -90, 110);
            if (needs > 0)
            {
                string t = needs > 9 ? "9+" : needs.ToString();
                using (var font = new Font("Segoe UI", size * (t.Length > 1 ? 0.40f : 0.56f), FontStyle.Bold, GraphicsUnit.Pixel))
                using (var brush = new SolidBrush(ink))
                {
                    var box = g.MeasureString(t, font, 100, StringFormat.GenericTypographic);
                    g.DrawString(t, font, brush, (size - box.Width) / 2 + 0.3f, (size - box.Height) / 2 + 0.5f, StringFormat.GenericTypographic);
                }
            }
            else using (var fill = new SolidBrush(quiet ? Color.FromArgb(light ? 90 : 150, ink) : ink)) g.FillEllipse(fill, (size - dot) / 2, (size - dot) / 2, dot, dot);
            return Icon.FromHandle(bitmap.GetHicon());
        }
    }

    // Tests: the icon in each state, on a dark and a light taskbar, enlarged, to a PNG file.
    public static void SavePreview(string file)
    {
        int[][] states = { new[] { 0, 0 }, new[] { 0, 1 }, new[] { 1, 0 }, new[] { 3, 1 }, new[] { 12, 0 } };
        int size = SystemInformation.SmallIconSize.Width, big = size * 6, gap = 12;
        using (var bmp = new Bitmap(states.Length * (big + gap) + gap, 2 * (big + gap) + gap))
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor; g.PixelOffsetMode = PixelOffsetMode.Half;
            for (int row = 0; row < 2; row++)
            {
                bool light = row == 1;
                using (var back = new SolidBrush(light ? Color.FromArgb(0xF3, 0xF3, 0xF3) : Color.FromArgb(0x20, 0x20, 0x20))) g.FillRectangle(back, 0, row * (big + gap) + gap / 2, bmp.Width, big + gap);
                for (int i = 0; i < states.Length; i++)
                    using (var icon = Draw(states[i][0], states[i][1] > 0, light))
                    using (var one = icon.ToBitmap()) g.DrawImage(one, gap + i * (big + gap), gap + row * (big + gap), big, big);
            }
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}
