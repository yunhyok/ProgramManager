using System.Drawing.Drawing2D;
using System.Globalization;
using ProgramManager.Core;

namespace ProgramManager;

internal sealed class ProgramTile : Control
{
    internal static readonly Color PanelColor = Color.FromArgb(43, 46, 52);
    internal static readonly Color Ink = Color.FromArgb(236, 238, 241);
    internal static readonly Color Muted = Color.FromArgb(182, 190, 202);
    internal static readonly Color Accent = Color.FromArgb(143, 193, 255);
    private static readonly Color[] Colors = [Color.FromArgb(71, 131, 204), Color.FromArgb(37, 148, 139),
        Color.FromArgb(135, 105, 192), Color.FromArgb(187, 101, 86), Color.FromArgb(51, 142, 187)];
    public LocalProgram? Local { get; private set; }
    public CatalogApp? App { get; private set; }
    public string Target { get; }
    public bool HasUpdate { get; private set; }
    public string Caption { get; private set; } = "";
    private Icon? _icon;
    private bool _dim, _loaded, _hover;

    public ProgramTile(string target)
    {
        Target = target;
        AccessibleRole = AccessibleRole.ListItem;
        Cursor = Cursors.Hand;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.Selectable | ControlStyles.StandardDoubleClick, true);
        TabStop = false;
    }

    public void Bind(LocalProgram? local, CatalogApp? app, bool update, string caption, bool host)
    {
        var versionChanged = Local?.InstalledVersion != local?.InstalledVersion;
        if (versionChanged && _icon != null)
        {
            _icon.Dispose();
            _icon = null;
            _loaded = false;
        }
        Local = local;
        App = app;
        var name = local?.Name ?? app!.Name;
        var dim = !host && Target.Length == 0;
        if (!versionChanged && Text == name && Caption == caption && HasUpdate == update && _dim == dim) return;
        Text = name;
        HasUpdate = update;
        Caption = caption;
        _dim = dim;
        AccessibleName = name + " · " + caption;
        Invalidate();
    }

    private async Task LoadIconAsync(int size)
    {
        try
        {
            var icon = await Task.Run(() => Ui.ProgramIcon(Target, size));
            if (IsDisposed) { icon?.Dispose(); return; }
            _icon = icon;
            Invalidate();
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or EntryPointNotFoundException) { }
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        var unit = Font.Height;
        Size = new Size(unit * 8, unit * 29 / 4);
        Margin = new Padding(Math.Max(3, unit / 4));
    }

    protected override bool IsInputKey(Keys keyData) => keyData is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; OnDoubleClick(EventArgs.Empty); return; }
        var tiles = Parent!.Controls;
        var index = tiles.IndexOf(this);
        var columns = tiles.Cast<Control>().TakeWhile(c => c.Top == tiles[0].Top).Count();
        var next = e.KeyCode switch
        {
            Keys.Left => index - 1, Keys.Right => index + 1, Keys.Up => index - columns, Keys.Down => index + columns,
            Keys.Home => 0, Keys.End => tiles.Count - 1, _ => index
        };
        if (next != index && next >= 0 && next < tiles.Count) tiles[next].Focus();
        else { base.OnKeyDown(e); return; }
        e.SuppressKeyPress = true;
    }

    protected override void OnMouseDown(MouseEventArgs e) { Focus(); base.OnMouseDown(e); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        var high = SystemInformation.HighContrast;
        var background = TabStop ? Color.FromArgb(42, 65, 95) : _hover ? Color.FromArgb(57, 62, 71) : PanelColor;
        var ink = Ink;
        var muted = HasUpdate ? Accent : Muted;
        if (high)
        {
            background = TabStop ? SystemColors.Highlight : SystemColors.Window;
            ink = muted = TabStop ? SystemColors.HighlightText : SystemColors.WindowText;
        }
        g.Clear(background);
        var u = Font.Height;
        var size = 3 * u;
        var icon = new Rectangle((Width - size) / 2, u / 2, size, size);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (!_loaded && Target.Length > 0)
        {
            _loaded = true;
            _ = LoadIconAsync(size);
        }
        if (_icon != null) g.DrawIcon(_icon, icon);
        else
        {
            var color = Colors[Text.Sum(c => (int)c) % Colors.Length];
            using var fill = new SolidBrush(color);
            using var path = new GraphicsPath();
            path.AddArc(icon.Left, icon.Top, u, u, 180, 90);
            path.AddArc(icon.Right - u, icon.Top, u, u, 270, 90);
            path.AddArc(icon.Right - u, icon.Bottom - u, u, u, 0, 90);
            path.AddArc(icon.Left, icon.Bottom - u, u, u, 90, 90);
            path.CloseFigure();
            g.FillPath(fill, path);
            var letters = string.Concat(Text.Split([' ', '-', '_', '.'], StringSplitOptions.RemoveEmptyEntries)
                .Take(2).Select(word => StringInfo.GetNextTextElement(word))).ToUpperInvariant();
            using var face = new Font(Font.FontFamily, Font.Size * 1.5f, FontStyle.Bold);
            TextRenderer.DrawText(g, letters, face, icon, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            if (_dim && !high)
            {
                using var fade = new SolidBrush(Color.FromArgb(135, background));
                g.FillRectangle(fade, icon);
            }
        }
        if (HasUpdate)
        {
            var badge = new Rectangle(icon.Right - u, icon.Top - u / 3, u * 3 / 2, u * 3 / 2);
            using var edge = new Pen(background, Math.Max(2, u / 4));
            using var fill = new SolidBrush(Color.FromArgb(255, 178, 62));
            g.DrawEllipse(edge, badge);
            g.FillEllipse(fill, badge);
            using var arrow = new Pen(Color.FromArgb(35, 35, 35), Math.Max(2, u / 7)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            var x = badge.Left + badge.Width / 2;
            var y = badge.Top + badge.Height / 2;
            g.DrawLines(arrow, new Point[] { new(x - u / 3, y), new(x, y - u / 3), new(x + u / 3, y) });
            g.DrawLine(arrow, x, y - u / 3, x, y + u / 3);
        }
        const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var name = new Rectangle(u / 3, icon.Bottom + u / 4, Width - 2 * (u / 3), 2 * u);
        TextRenderer.DrawText(g, Text, Font, name, ink, center | TextFormatFlags.WordBreak);
        using var small = new Font(Font.FontFamily, Font.Size * 0.9f);
        TextRenderer.DrawText(g, Caption, small, new Rectangle(4, Height - u * 5 / 4, Width - 8, u), muted, center | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        if (TabStop)
        {
            using var border = new Pen(high ? ink : Focused ? Accent : Color.FromArgb(85, 146, 214), Focused ? Math.Max(2, u / 7) : Math.Max(1, u / 12));
            g.DrawRectangle(border, 1, 1, Width - 3, Height - 3);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _icon?.Dispose();
        base.Dispose(disposing);
    }
}
