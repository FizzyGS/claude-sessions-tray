// SessionsTray: the icon next to the clock, the app logo plus what is going on.
//   a number        that many sessions need you
//   a green dot     something is working
//   just the logo   quiet
// Redrawn only when something changes. Icon drawing and Start with Windows follow BudsTray.cs.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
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

    public void Update(int needs, int working, string tip)
    {
        string state = needs + "/" + (working > 0);
        string text = tip.Length > 63 ? tip.Substring(0, 63) : tip;   // Windows allows 63 characters
        if (icon.Text != text) icon.Text = text;
        if (state == drawn) return;
        drawn = state;
        var old = icon.Icon;
        icon.Icon = Draw(needs, working > 0);
        if (old != null) { DestroyIcon(old.Handle); old.Dispose(); }
    }

    // The logo is a picture inside the program (see the build line); only the live part is drawn on top.
    static Bitmap Logo(string name, int size)
    {
        var bitmap = new Bitmap(size, size);
        using (var stream = typeof(SessionsTray).Assembly.GetManifestResourceStream(name))
        using (var logo = new Bitmap(stream))
        using (var g = Graphics.FromImage(bitmap))
        using (var look = new ImageAttributes())
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            look.SetWrapMode(WrapMode.TileFlipXY);   // no pale edge from the scaling
            g.DrawImage(logo, new Rectangle(0, 0, size, size), 0, 0, logo.Width, logo.Height, GraphicsUnit.Pixel, look);
        }
        return bitmap;
    }

    static Icon Draw(int needs, bool working)
    {
        int size = SystemInformation.SmallIconSize.Width;
        using (var bitmap = Logo(needs > 0 ? "tray-count.png" : "tray.png", size))
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (needs > 0)
                using (var path = new GraphicsPath())
                using (var family = new FontFamily("Segoe UI"))
                {
                    string t = needs > 9 ? "9+" : needs.ToString();
                    path.AddString(t, family, (int)FontStyle.Bold, size * (t.Length > 1 ? 0.62f : 0.86f), PointF.Empty, StringFormat.GenericTypographic);
                    var box = path.GetBounds();   // centred on the digits themselves, not on the line of text
                    g.TranslateTransform((size - box.Width) / 2 - box.X, (size - box.Height) / 2 - box.Y);
                    g.FillPath(Brushes.White, path);
                }
            else if (working)
            {
                float d = size * 0.4f, at = size - d, edge = size * 0.06f;
                using (var gap = new SolidBrush(Color.FromArgb(0x8A, 0x2A, 0x0C))) g.FillEllipse(gap, at - edge, at - edge, d + edge, d + edge);
                using (var dot = new SolidBrush(Color.FromArgb(0x35, 0xD0, 0x7F))) g.FillEllipse(dot, at, at, d - 0.5f, d - 0.5f);
            }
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
                    using (var icon = Draw(states[i][0], states[i][1] > 0))
                    using (var one = icon.ToBitmap()) g.DrawImage(one, gap + i * (big + gap), gap + row * (big + gap), big, big);
            }
            bmp.Save(file, System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    public void Dispose() { icon.Visible = false; icon.Dispose(); }
}
