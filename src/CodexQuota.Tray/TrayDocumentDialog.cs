using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using CodexQuota.Core;

namespace CodexQuota.Tray;

/// <summary>Common transcript sheet for the tray. Only the diagnostic action touches the clipboard.</summary>
internal sealed class TrayDocumentDialog : Form
{
    private readonly Rectangle _workArea;
    private readonly bool _diagnostic;
    private readonly Color _canvas, _paper, _ink, _muted, _outline, _accent, _secondary;
    private readonly List<Font> _fonts = new();
    private float _scale = 1;
    private readonly string _heading, _subtitle, _category, _payload;
    private readonly UpdateNote[] _notes;
    internal RichTextBox Document { get; private set; } = null!;
    internal Button? CopyButton { get; private set; }

    internal TrayDocumentDialog(Rectangle area, string title, UpdateNote[] notes)
        : this(area, "更新详情", title, "本次更新", "", notes, false) { }

    internal TrayDocumentDialog(Rectangle area, string version, string details)
        : this(area, "连接诊断", "CodexQuotaTray " + version, "诊断快照", details, Array.Empty<UpdateNote>(), true) { }

    private TrayDocumentDialog(Rectangle area, string heading, string subtitle, string category,
        string payload, UpdateNote[] notes, bool diagnostic)
    {
        _workArea = area;
        _heading = heading;
        _subtitle = subtitle;
        _category = category;
        _payload = payload;
        _notes = notes;
        _diagnostic = diagnostic;
        var dark = WindowsAppTheme.IsDark;
        var contrast = SystemInformation.HighContrast;
        Color Tone(int light, int night) => Color.FromArgb(unchecked((int)0xFF000000) | (dark ? night : light));
        _canvas = contrast ? SystemColors.Window : Tone(0xF4F5F8, 0x212226);
        _paper = contrast ? SystemColors.Window : Tone(0xFFFFFF, 0x2B2D33);
        _ink = contrast ? SystemColors.WindowText : Tone(0x1A1C22, 0xF0F1F5);
        _muted = contrast ? SystemColors.WindowText : Tone(0x575D6B, 0xBFC3CD);
        _outline = contrast ? SystemColors.WindowText : Tone(0xDEE1E8, 0x444751);
        _accent = contrast ? SystemColors.Highlight : Tone(0x1760CD, 0x3070D6);
        _secondary = contrast ? SystemColors.Control : Tone(0xE8EBF1, 0x393D49);
        AutoScaleMode = AutoScaleMode.None; // Coordinates are explicitly scaled to the selected monitor.
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = true;
        DoubleBuffered = true;
        BackColor = _canvas;
        ForeColor = _ink;
        Text = heading;
        AccessibleName = heading;
        Location = new Point(area.Left + 1, area.Top + 1);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ClassStyle |= 0x00020000; // CS_DROPSHADOW where available.
            return parameters;
        }
    }

    private int Px(int size) => Math.Max(1, (int)Math.Round(size * _scale));
    private Font UseFont(float size, FontStyle weight = FontStyle.Regular, string face = "Microsoft YaHei UI")
    {
        var font = new Font(face, Math.Max(1f, size * _scale), weight, GraphicsUnit.Pixel);
        _fonts.Add(font);
        return font;
    }

    protected override void OnLoad(EventArgs e)
    {
        PrepareLayout();
        base.OnLoad(e);
    }

    internal void PrepareLayout()
    {
        if (Document is not null) return;
        _ = Handle;
        var logical = _diagnostic ? new Size(920, 650) : new Size(720, 500);
        _scale = Math.Max(.35f, Math.Min(DeviceDpi / 96f, Math.Min(
            Math.Max(1, _workArea.Width - 32) / (float)logical.Width,
            Math.Max(1, _workArea.Height - 32) / (float)logical.Height)));
        Size = new Size(Math.Min(_workArea.Width, Px(logical.Width)), Math.Min(_workArea.Height, Px(logical.Height)));
        MinimumSize = new Size(Math.Min(Width, Px(_diagnostic ? 580 : 530)), Math.Min(Height, Px(380)));
        Location = new Point(_workArea.Left + Math.Max(0, (_workArea.Width - Width) / 2),
            _workArea.Top + Math.Max(0, (_workArea.Height - Height) / 2));
        Padding = new Padding(Px(25), Px(14), Px(25), Px(12));
        UpdateCorners();

        var header = new Panel { Dock = DockStyle.Top, Size = new Size(Math.Max(1, ClientSize.Width - Padding.Horizontal), Px(98)), BackColor = _canvas };
        var heading = new Label
        {
            Text = _heading, ForeColor = _ink, Font = UseFont(27, FontStyle.Bold),
            Location = new Point(Px(4), Px(12)), AutoSize = true
        };
        var subtitle = new Label
        {
            Text = _subtitle, ForeColor = _muted, Font = UseFont(14),
            Location = new Point(Px(5), Px(50)), AutoSize = true
        };
        var close = MakeButton("×", primary: false, round: true);
        close.AccessibleName = "关闭窗格";
        close.Size = new Size(Px(30), Px(30));
        close.Location = new Point(Math.Max(0, ClientSize.Width - Padding.Horizontal - Px(30)), Px(9));
        close.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        close.Click += (_, _) => Close();
        header.Controls.AddRange(new Control[] { heading, subtitle, close });
        header.Resize += (_, _) => close.Left = Math.Max(0, header.ClientSize.Width - close.Width);
        header.MouseDown += DragHeader;
        heading.MouseDown += DragHeader;
        subtitle.MouseDown += DragHeader;

        var footer = new Panel { Dock = DockStyle.Bottom, Height = Px(63), BackColor = _canvas };
        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = Px(255), FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false, Padding = new Padding(0, Px(15), 0, 0)
        };
        var done = MakeButton("完成", primary: true);
        done.DialogResult = DialogResult.OK;
        actions.Controls.Add(done);
        footer.Controls.Add(actions);
        AcceptButton = done;
        CancelButton = done;
        if (_diagnostic)
        {
            var status = new Label
            {
                Text = "仅本地快照 · 不发起新查询", ForeColor = _muted, Font = UseFont(12),
                AutoSize = true, Location = new Point(Px(5), Px(23))
            };
            var copy = MakeButton("复制全部", primary: false);
            CopyButton = copy;
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(_payload, TextDataFormat.UnicodeText); status.Text = "已复制全部诊断"; }
                catch (ExternalException) { status.Text = "剪贴板正忙，请重试"; }
            };
            actions.Controls.Add(copy);
            footer.Controls.Add(status);
        }

        var card = new Panel { Dock = DockStyle.Fill, BackColor = _paper, Padding = new Padding(Px(19), Px(14), Px(19), Px(13)) };
        card.Resize += (_, _) => Round(card, Px(14));
        card.Paint += (_, e) => DrawOutline(e.Graphics, card.ClientRectangle, Px(14));
        var cardHeading = new Label
        {
            Text = _category, ForeColor = _muted, Font = UseFont(13, FontStyle.Bold), Dock = DockStyle.Top,
            Height = Px(32)
        };
        var normal = UseFont(_diagnostic ? 14 : 16, face: _diagnostic ? "Consolas" : "Microsoft YaHei UI");
        var bold = UseFont(16, FontStyle.Bold);
        Document = new RichTextBox
        {
            Dock = DockStyle.Fill, BorderStyle = BorderStyle.None, BackColor = _paper, ForeColor = _ink,
            Font = normal, ReadOnly = true, DetectUrls = false, WordWrap = true,
            ScrollBars = RichTextBoxScrollBars.Vertical, AccessibleName = _category
        };
        if (_diagnostic)
        {
            Document.Text = _payload;
            var displayed = Document.Text; // Native rich edit may normalize line endings.
            var strong = UseFont(15, FontStyle.Bold);
            foreach (var section in new[] { "当前轮：", "最近完成轮：", "公共重置信息", "最近本地响应元数据：" })
            {
                var at = displayed.IndexOf("\n" + section, StringComparison.Ordinal);
                if (at < 0) continue;
                Document.Select(at + 1, section.Length);
                Document.SelectionFont = strong;
                Document.SelectionColor = _ink;
            }
        }
        else
        {
            foreach (var note in _notes)
            {
                Document.SelectionFont = bold;
                Document.SelectionColor = _ink;
                Document.AppendText(note.Heading + "\r\n");
                Document.SelectionFont = normal;
                Document.SelectionColor = _muted;
                Document.AppendText(note.Detail + "\r\n\r\n");
            }
        }
        Document.Select(0, 0);
        Document.ScrollToCaret();
        card.Controls.Add(Document);
        card.Controls.Add(cardHeading);
        Controls.Add(card);
        Controls.Add(footer);
        Controls.Add(header);
        ActiveControl = done;
    }

    private Button MakeButton(string caption, bool primary, bool round = false)
    {
        var button = new Button
        {
            Text = caption, UseVisualStyleBackColor = false, BackColor = primary ? _accent : _secondary,
            ForeColor = primary ? SystemInformation.HighContrast ? SystemColors.HighlightText : Color.White : _ink, FlatStyle = FlatStyle.Flat,
            Font = UseFont(round ? 19 : 14, FontStyle.Bold),
            Size = new Size(Px(104), Px(35)), Margin = new Padding(Px(9), 0, 0, 0), Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.SizeChanged += (_, _) => Round(button, round ? button.Width / 2 : Px(10));
        Round(button, round ? button.Width / 2 : Px(10));
        return button;
    }

    private static void Round(Control target, int radius)
    {
        if (target.Width < 2 || target.Height < 2) return;
        using var path = HoverCardRenderer.Rounded(new RectangleF(0, 0, target.Width, target.Height), radius);
        var old = target.Region;
        target.Region = new Region(path);
        old?.Dispose();
    }

    private void UpdateCorners() => Round(this, Px(20));

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (IsHandleCreated) UpdateCorners();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        DrawOutline(e.Graphics, ClientRectangle, Px(20));
    }

    private void DrawOutline(Graphics graphics, Rectangle bounds, int radius)
    {
        if (bounds.Width < 2 || bounds.Height < 2) return;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var edge = HoverCardRenderer.Rounded(new RectangleF(.5f, .5f, bounds.Width - 1, bounds.Height - 1), radius);
        using var pen = new Pen(_outline);
        graphics.DrawPath(pen, edge);
    }

    private void DragHeader(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        ReleaseCapture();
        SendMessage(Handle, 0x00A1, new IntPtr(2), IntPtr.Zero); // WM_NCLBUTTONDOWN, HTCAPTION
    }

    protected override void WndProc(ref Message message)
    {
        base.WndProc(ref message);
        if (message.Msg == 0x0084 && message.Result.ToInt32() == 1 && ClientSize.Width > 0)
        {
            var packed = message.LParam.ToInt64();
            var point = PointToClient(new Point(unchecked((short)packed), unchecked((short)(packed >> 16))));
            if (point.X >= ClientSize.Width - Px(15) && point.Y >= ClientSize.Height - Px(15))
                message.Result = new IntPtr(17); // HTBOTTOMRIGHT
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { foreach (var font in _fonts) font.Dispose(); _fonts.Clear(); }
    }
}
