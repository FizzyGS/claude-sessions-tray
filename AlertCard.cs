// AlertCard: the pop-ups, stacked in the bottom right corner. They never take keyboard focus
// (WS_EX_NOACTIVATE), so typing elsewhere is not interrupted.
//   Needs you   stays until clicked, dismissed or answered
//   Done        fades after 6 seconds

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Windows.Forms;

enum AlertKind { Needs, Done }

class AlertCard : Form
{
    public readonly string Key;
    public readonly AlertKind Kind;
    public readonly SessionInfo Session;
    public event Action<AlertCard> Clicked, Dismissed;
    public DateTime ShownAt = DateTime.Now;
    readonly float z;
    readonly string line1, line2;
    bool overClose, over;

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    public AlertCard(AlertKind kind, SessionInfo s)
    {
        Kind = kind; Session = s; Key = s.Key;
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) z = g.DpiX / 96f;
        FormBorderStyle = FormBorderStyle.None; StartPosition = FormStartPosition.Manual; ShowInTaskbar = false; TopMost = true;
        BackColor = CardForm.Card; DoubleBuffered = true;
        Font = new Font("Segoe UI", 13 * z, GraphicsUnit.Pixel);
        Size = new Size((int)(340 * z), (int)(62 * z));
        Text = "Claude Sessions";
        line1 = s.Title;
        string tag = s.Project ?? "";
        line2 = kind == AlertKind.Needs ? Launcher.Reason(s) + (tag != "" ? "  ·  " + tag : "")
              : "Done" + (tag != "" ? "  ·  " + tag : "");
        Cursor = Cursors.Hand;
    }

    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var p = base.CreateParams; p.ExStyle |= 0x88 | 0x08000000; return p; }   // topmost, tool window, never activates
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int round = 2;
        DwmSetWindowAttribute(Handle, 33, ref round, 4);
    }

    Rectangle CloseRect { get { return new Rectangle(Width - (int)(34 * z), (int)(8 * z), (int)(26 * z), (int)(26 * z)); } }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool c = CloseRect.Contains(e.Location);
        if (c != overClose || !over) { overClose = c; over = true; Invalidate(); }
    }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); over = overClose = false; Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left && e.Button != MouseButtons.Right) return;
        if (e.Button == MouseButtons.Right || CloseRect.Contains(e.Location)) { if (Dismissed != null) Dismissed(this); }
        else if (Clicked != null) Clicked(this);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(over ? Color.FromArgb(0x26, 0x25, 0x22) : CardForm.Card);
        Color accent = Kind == AlertKind.Done ? CardForm.Ink : CardForm.Low;
        // badge on the left: ring with a mark inside
        float d = 26 * z, x = 16 * z, y = (Height - d) / 2;
        using (var pen = new Pen(accent, 2f * z))
        {
            if (Kind == AlertKind.Needs) using (var fill = new SolidBrush(accent)) g.FillEllipse(fill, x, y, d, d);
            else g.DrawEllipse(pen, x + z, y + z, d - 2 * z, d - 2 * z);
            float cx = x + d / 2, cy = y + d / 2;
            if (Kind == AlertKind.Needs)
            {
                using (var mark = new Pen(CardForm.Card, 2.2f * z) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                { g.DrawLine(mark, cx, cy - 6 * z, cx, cy + 1.5f * z); g.DrawLine(mark, cx, cy + 6 * z, cx, cy + 6.2f * z); }
            }
            else { pen.StartCap = pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round; g.DrawLines(pen, new[] { new PointF(cx - 5.5f * z, cy), new PointF(cx - 1.5f * z, cy + 4 * z), new PointF(cx + 6 * z, cy - 4 * z) }); }
        }
        const TextFormatFlags Line = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
        int tx = (int)(54 * z), tw = Width - tx - (int)(40 * z);
        using (var semi = new Font("Segoe UI Semibold", 14 * z, GraphicsUnit.Pixel))
            TextRenderer.DrawText(g, line1, semi, new Rectangle(tx, (int)(9 * z), tw, (int)(22 * z)), CardForm.Ink, Line);
        TextRenderer.DrawText(g, line2, Font, new Rectangle(tx, (int)(31 * z), Width - tx - (int)(14 * z), (int)(20 * z)), Kind == AlertKind.Done ? CardForm.Quiet : CardForm.Low, Line);
        var c = CloseRect;
        if (overClose) using (var fill = new SolidBrush(CardForm.Track)) g.FillEllipse(fill, c);
        float ca = 4 * z, ccx = c.X + c.Width / 2f, ccy = c.Y + c.Height / 2f;
        using (var pen = new Pen(CardForm.Quiet, 1.4f * z)) { g.DrawLine(pen, ccx - ca, ccy - ca, ccx + ca, ccy + ca); g.DrawLine(pen, ccx + ca, ccy - ca, ccx - ca, ccy + ca); }
        using (var edge = new Pen(CardForm.Track)) g.DrawRectangle(edge, 0, 0, Width - 1, Height - 1);
    }
}

// The pile of pop-ups. One per session and kind; a new one for the same session replaces the old.
class AlertStack
{
    public event Action<SessionInfo> Opened;
    readonly List<AlertCard> cards = new List<AlertCard>();
    public Func<int> BottomLimit = () => Screen.PrimaryScreen.WorkingArea.Bottom - 20;   // set by the app: above the card when it is open

    public int Count { get { return cards.Count; } }

    public bool Has(string key, AlertKind kind) { foreach (var c in cards) if (c.Key == key && c.Kind == kind) return true; return false; }

    public void Show(AlertKind kind, SessionInfo s)
    {
        Remove(s.Key, kind);
        var card = new AlertCard(kind, s);
        card.Clicked += c => { Close(c); if (Opened != null) Opened(c.Session); };
        card.Dismissed += Close;
        cards.Add(card);
        Layout();
        card.Show();
        card.ShownAt = DateTime.Now;
    }

    // The session was answered (or went away): the Needs pop-up goes too.
    public void Remove(string key, AlertKind kind)
    {
        foreach (var c in cards.ToArray()) if (c.Key == key && c.Kind == kind) Close(c);
    }

    public void SaveAll(string prefix)
    {
        int i = 0;
        foreach (var c in cards)
            using (var bmp = new Bitmap(c.Width, c.Height)) { c.DrawToBitmap(bmp, new Rectangle(0, 0, c.Width, c.Height)); bmp.Save(prefix + "-alert" + (i++) + "-" + c.Kind + ".png", System.Drawing.Imaging.ImageFormat.Png); }
    }

    public void RemoveAllFor(string key) { foreach (var c in cards.ToArray()) if (c.Key == key) Close(c); }

    void Close(AlertCard c)
    {
        cards.Remove(c);
        try { c.Close(); c.Dispose(); } catch { }
        Layout();
    }

    public void Tick()
    {
        bool moved = false;
        foreach (var c in cards.ToArray())
        {
            if (c.Kind != AlertKind.Done) continue;
            double age = (DateTime.Now - c.ShownAt).TotalSeconds;
            if (c.ClientRectangle.Contains(c.PointToClient(Cursor.Position)) && age < 6) { c.ShownAt = c.ShownAt + TimeSpan.FromMilliseconds(100); continue; }   // stays while the pointer is on it
            if (age >= 6.5) { Close(c); moved = true; }
            else if (age > 6) c.Opacity = 1 - (age - 6) / 0.5;
        }
        if (!moved && cards.Count > 0) Layout();
    }

    void Layout()
    {
        var area = Screen.PrimaryScreen.WorkingArea;
        int bottom = BottomLimit();
        for (int i = cards.Count - 1; i >= 0; i--)   // newest at the bottom
        {
            var c = cards[i];
            int h = c.Height, gap = (int)(8 * c.DeviceDpiScale());
            int top = bottom - h;
            if (top < area.Top) { if (c.Visible) c.Hide(); continue; }   // no room: waits until others close
            c.Location = new Point(area.Right - c.Width - (int)(20 * c.DeviceDpiScale()), top);
            if (!c.Visible && c.IsHandleCreated) c.Show();
            bottom = top - gap;
        }
    }
}

static class AlertCardExtensions
{
    public static float DeviceDpiScale(this Control c) { using (var g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f; }
}

// Soft sounds, made in memory: no files, no downloads.
static class Chime
{
    static SoundPlayer needs, done;

    static SoundPlayer Make(double[] notes)
    {
        const int rate = 22050;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        double each = 0.22; int per = (int)(rate * each), n = per * notes.Length + (int)(rate * 0.25);
        w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + n * 2); w.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(n * 2);
        var samples = new double[n];
        for (int k = 0; k < notes.Length; k++)
            for (int i = 0; i < (int)(rate * 0.5) && k * per + i < n; i++)
            {
                double t = i / (double)rate, env = Math.Min(1, t / 0.012) * Math.Exp(-t * 7);   // soft attack, gentle fade
                samples[k * per + i] += Math.Sin(2 * Math.PI * notes[k] * t) * env * 0.16;
            }
        foreach (var s in samples) w.Write((short)(Math.Max(-1, Math.Min(1, s)) * 32767));
        w.Flush(); ms.Position = 0;
        var p = new SoundPlayer(ms); p.Load();
        return p;
    }

    public static void Play(AlertKind kind)
    {
        try
        {
            if (kind == AlertKind.Done) { if (done == null) done = Make(new[] { 659.25, 880.0 }); done.Play(); }
            else { if (needs == null) needs = Make(new[] { 783.99, 659.25, 783.99 }); needs.Play(); }
        }
        catch { }
    }
}
