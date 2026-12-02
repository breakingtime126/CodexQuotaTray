using System.Diagnostics;
using System.Drawing.Drawing2D;
using CodexQuota.Core;

namespace CodexQuota.Tray;

internal sealed class TrayUpdatePopup : Form
{
    private const int LogicalWidth = 338, LogicalHeight = 174;
    private readonly string _title;
    private readonly UpdateNote[] _notes;
    private readonly Rectangle _workArea;
    private readonly bool _dark = WindowsAppTheme.IsDark, _contrast = SystemInformation.HighContrast;
    private readonly Stopwatch _visible = new();
    private readonly System.Windows.Forms.Timer _timer = new();
    private Rectangle _dismiss, _more;
    private float _scale = 1;
    private bool _hasMore;

    internal TrayUpdatePopup(Version version, UpdateNote[] notes, Rectangle workArea)
    {
        _title = "已更新至 " + version;
        _notes = notes;
        _workArea = workArea;
        AccessibleName = _title;
        AccessibleDescription = string.Join("；", notes.Take(UpdateNotice.PreviewLimit).Select(n => n.Heading + "：" + n.Detail));
        AccessibleRole = AccessibleRole.Alert;
        Text = _title;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        DoubleBuffered = true;
        Location = new Point(workArea.Right - 1, workArea.Bottom - 1);
        _timer.Tick += (_, _) =>
        {
            var left = UpdateNotice.Duration - _visible.Elapsed;
            if (left <= TimeSpan.Zero) Close();
            else _timer.Interval = Math.Max(1, (int)Math.Ceiling(left.TotalMilliseconds));
        };
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var value = base.CreateParams;
            value.ExStyle |= 0x08000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            value.ClassStyle |= 0x00020000; // CS_DROPSHADOW, where supported.
            return value;
        }
    }

    private Color Tone(int light, int dark) => Color.FromArgb(unchecked((int)0xFF000000) | (_dark ? dark : light));
    private Color Surface => _contrast ? SystemColors.Window : Tone(0xFBFBFD, 0x242529);
    private Color Strong => _contrast ? SystemColors.WindowText : Tone(0x1E1E22, 0xF9F9FC);
    private Color Soft => _contrast ? SystemColors.WindowText : Tone(0x4F505A, 0xCFCFD7);

    internal void PrepareLayout()
    {
        _ = Handle;
        _scale = Math.Max(.25f, Math.Min(DeviceDpi / 96f,
            Math.Min((_workArea.Width - 24) / (float)LogicalWidth, (_workArea.Height - 24) / (float)LogicalHeight)));
        var w = Px(LogicalWidth); var h = Px(LogicalHeight); var gap = Px(16);
        Bounds = new Rectangle(Math.Max(_workArea.Left, _workArea.Right - w - gap),
            Math.Max(_workArea.Top, _workArea.Bottom - h - gap), w, h);
        _dismiss = new Rectangle(w - Px(39), Px(10), Px(28), Px(28));
        _more = new Rectangle(w - Px(86), h - Px(34), Px(68), Px(24));
        using var border = HoverCardRenderer.Rounded(new RectangleF(0, 0, Width, Height), Px(19));
        var previous = Region;
        Region = new Region(border);
        previous?.Dispose();
    }

    internal void ShowForUpdate()
    {
        PrepareLayout();
        Show();
        _visible.Start();
        _timer.Interval = (int)UpdateNotice.Duration.TotalMilliseconds;
        _timer.Start();
    }

    private int Px(int logical) => Math.Max(1, (int)Math.Round(logical * _scale));

    protected override void OnPaint(PaintEventArgs e) => PaintCard(e.Graphics);

    internal bool PaintCard(Graphics g)
    {
        g.Clear(Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var border = HoverCardRenderer.Rounded(new RectangleF(.5f, .5f, Width - 1, Height - 1), Px(19));
        using var outline = new Pen(_contrast ? Strong : Tone(0xE2E4EB, 0x494A51), Math.Max(1, _scale));
        g.DrawPath(outline, border);
        using var badge = new SolidBrush(_contrast ? Surface : Tone(0xE1F4E6, 0x2A4638));
        g.FillEllipse(badge, Px(16), Px(16), Px(35), Px(35));
        using var check = new Pen(_contrast ? Strong : Tone(0x218744, 0x69DF92), Px(2))
            { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        g.DrawLines(check, new[] { new Point(Px(26), Px(34)), new Point(Px(32), Px(39)), new Point(Px(41), Px(29)) });

        using var description = new Font("Microsoft YaHei UI", Px(13), FontStyle.Regular, GraphicsUnit.Pixel);
        using var label = new Font("Microsoft YaHei UI", Px(13), FontStyle.Bold, GraphicsUnit.Pixel);
        using var brand = new Font("Segoe UI", Px(12), FontStyle.Regular, GraphicsUnit.Pixel);
        using var title = new Font("Microsoft YaHei UI", Px(17), FontStyle.Bold, GraphicsUnit.Pixel);
        const TextFormatFlags measure = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        const TextFormatFlags flags = measure | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
        void Draw(string value, Font font, Rectangle area, Color color, TextFormatFlags extra = 0) =>
            TextRenderer.DrawText(g, value, font, area, color, flags | extra);
        Draw("CodexQuotaTray", brand, new(Px(62), Px(13), Px(226), Px(20)), Soft);
        Draw(_title, title, new(Px(62), Px(34), Px(226), Px(25)), Strong);
        using var dot = new SolidBrush(Soft);
        var clipped = false;
        for (var i = 0; i < Math.Min(_notes.Length, UpdateNotice.PreviewLimit); i++)
        {
            var note = _notes[i]; var y = Px(66 + i * 22); var heading = note.Heading + "：";
            var measured = TextRenderer.MeasureText(g, heading, label, Size.Empty, measure).Width;
            var labelWidth = Math.Min(Px(135), measured + 1);
            var detailWidth = Math.Max(1, Width - Px(51) - labelWidth);
            clipped |= measured > labelWidth || TextRenderer.MeasureText(g, note.Detail, description, Size.Empty, measure).Width > detailWidth;
            g.FillEllipse(dot, Px(21), y + Px(9), Px(4), Px(4));
            Draw(heading, label, new(Px(32), y, labelWidth, Px(21)), Strong);
            Draw(note.Detail, description, new(Px(32) + labelWidth, y, detailWidth, Px(21)), Soft);
        }
        _hasMore = UpdateNotice.HasMore(_notes.Length, clipped);
        if (_hasMore)
        {
            using var pill = HoverCardRenderer.Rounded(_more, Px(12));
            using var tint = new SolidBrush(_contrast ? SystemColors.Highlight : Tone(0xEBEFF8, 0x373A45));
            g.FillPath(tint, pill);
            Draw("更多 ›", label, _more, _contrast ? SystemColors.HighlightText : Tone(0x2A53A1, 0x9BB9FF),
                TextFormatFlags.HorizontalCenter);
        }
        using var closeSurface = new SolidBrush(_contrast ? SystemColors.Control : Tone(0xEBECF1, 0x3B3C41));
        g.FillEllipse(closeSurface, _dismiss);
        using var close = new Pen(Soft, Math.Max(1, _scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        var x = _dismiss.Left + _dismiss.Width / 2; var cy = _dismiss.Top + _dismiss.Height / 2; var d = Px(4);
        g.DrawLine(close, x - d, cy - d, x + d, cy + d);
        g.DrawLine(close, x + d, cy - d, x - d, cy + d);
        return _hasMore;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = _dismiss.Contains(e.Location) || (_hasMore && _more.Contains(e.Location)) ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        if (_dismiss.Contains(e.Location)) Close();
        else if (_hasMore && _more.Contains(e.Location))
        {
            Close();
            ShowDetails();
        }
    }

    private void ShowDetails()
    {
        using var dialog = new Form
        {
            Text = _title + " · 更新详情", StartPosition = FormStartPosition.CenterScreen,
            Size = new(480, 330), MinimumSize = new(320, 230), ShowInTaskbar = true,
            BackColor = Surface, ForeColor = Strong
        };
        using var normal = new Font("Microsoft YaHei UI", 10f);
        using var bold = new Font(normal, FontStyle.Bold);
        using var text = new RichTextBox
        {
            ReadOnly = true, DetectUrls = false, Dock = DockStyle.Fill, BorderStyle = BorderStyle.None,
            BackColor = Surface, ForeColor = Strong, Font = normal, AccessibleName = "更新详情"
        };
        using var panel = new Panel { Dock = DockStyle.Fill, Padding = new(18) };
        using var dismiss = new Button { Text = "关闭", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 34 };
        foreach (var note in _notes)
        {
            text.SelectionFont = bold;
            text.AppendText(note.Heading + "\r\n");
            text.SelectionFont = normal;
            text.AppendText(note.Detail + "\r\n\r\n");
        }
        text.Select(0, 0);
        panel.Controls.Add(text);
        panel.Controls.Add(dismiss);
        dialog.Controls.Add(panel);
        dialog.CancelButton = dismiss;
        dialog.ShowDialog();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
