namespace AdhdTimeOrganizer.ActivityTracking.Desktop;

/// <summary>
/// A tab control that follows dark mode (prompt 22.6). Windows draws a tab control in the light theme whatever the app's
/// colour mode — the headers, the frame round the page, the selected tab's raised edge — and owner-drawn headers still leave
/// the frame and the edge light (seen 2026-11-24, .NET 10.0.103). So in dark mode it paints all of itself; clicks and the
/// keyboard (Ctrl+Tab, the arrows) stay Windows'. Light mode and high contrast are drawn by Windows, as any tab control.
/// </summary>
internal sealed class ThemedTabControl : TabControl
{
    private readonly bool _painted = FormAccessibility.Dark;

    public ThemedTabControl()
    {
        if (_painted)
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!_painted)
        {
            base.OnPaint(e);
            return;
        }

        var back = SystemColors.Control;
        var line = FormAccessibility.Blend(back, SystemColors.ControlText, 0.25);
        var unselected = FormAccessibility.Blend(back, SystemColors.ControlText, 0.08);
        var g = e.Graphics;

        using (var brush = new SolidBrush(back)) g.FillRectangle(brush, ClientRectangle);

        // The frame round the page, one pixel outside it.
        var page = DisplayRectangle;
        page.Inflate(1, 1);
        using var pen = new Pen(line);
        g.DrawRectangle(pen, page.X, page.Y, page.Width - 1, page.Height - 1);

        for (var i = 0; i < TabCount; i++)
        {
            var tab = GetTabRect(i);
            var selected = i == SelectedIndex;
            if (selected)
            {
                // Taller, and open at the bottom into the page, as Windows draws the selected tab.
                tab = Rectangle.FromLTRB(tab.Left, tab.Top - 2, tab.Right, page.Top + 1);
            }

            using (var brush = new SolidBrush(selected ? back : unselected)) g.FillRectangle(brush, tab);
            g.DrawLine(pen, tab.Left, tab.Bottom - 1, tab.Left, tab.Top);
            g.DrawLine(pen, tab.Left, tab.Top, tab.Right - 1, tab.Top);
            g.DrawLine(pen, tab.Right - 1, tab.Top, tab.Right - 1, tab.Bottom - 1);

            TextRenderer.DrawText(g, TabPages[i].Text, Font, tab, SystemColors.ControlText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            if (selected && Focused && ShowFocusCues)
            {
                var focus = tab;
                focus.Inflate(-3, -3);
                ControlPaint.DrawFocusRectangle(g, focus, SystemColors.ControlText, back);
            }
        }
    }

    // Windows repaints only the headers that changed; the painted ones are all ours, so redraw the strip.
    protected override void OnSelectedIndexChanged(EventArgs e)
    {
        base.OnSelectedIndexChanged(e);
        if (_painted) Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        if (_painted) Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        if (_painted) Invalidate();
    }
}
