// Small, self-contained custom-drawn controls so the native WinForms app can
// get closer to the rounded-corner / soft-border look of the Claude Design
// mockup, without pulling in a UI framework rewrite (WPF, etc). Everything
// here is owner-drawn with GDI+; there is no theming engine behind it.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Attentio
{
    internal static class UiPaint
    {
        /// Builds a rounded-rectangle path. Used by every rounded control
        /// below so the corner math lives in exactly one place.
        public static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            var path = new GraphicsPath();
            if (radius <= 0 || bounds.Width <= 0 || bounds.Height <= 0)
            {
                path.AddRectangle(bounds);
                return path;
            }

            int d = radius * 2;
            d = Math.Min(d, Math.Min(bounds.Width, bounds.Height));

            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    /// A fully custom-painted, rounded-corner button. Button still handles
    /// click/enabled/focus plumbing - this class only replaces how it draws
    /// itself, so every existing call site (.Text, .Enabled, .Click += ...)
    /// keeps working unchanged.
    internal sealed class RoundedButton : Button
    {
        public int CornerRadius { get; set; } = 10;

        /// The button's "resting" fill color. Named distinctly from the
        /// inherited BackColor property (which WinForms' Button plumbing
        /// also reads/writes for other purposes) so paint logic always has
        /// one unambiguous source of truth.
        public Color DesignBackColor { get; set; } = Theme.Surface;

        /// Fill color while hovered. Color.Empty means "no hover effect".
        public Color HoverBackColor { get; set; } = Color.Empty;

        public Color BorderColor { get; set; } = Color.Transparent;
        public int BorderThickness { get; set; } = 0;

        private bool _hover;

        public RoundedButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                      ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                      ControlStyles.SupportsTransparentBackColor, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            Cursor = Cursors.Hand;
            BackColor = Color.Transparent;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Paint the parent's background first so the corners "outside"
            // the rounded path (which Button's base rectangle would
            // otherwise leave filled with the default control color) match
            // whatever sits behind this button instead of showing square
            // artifacts at the corners.
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiPaint.RoundedRect(rect, CornerRadius))
            {
                Color fill = DesignBackColor;
                if (!Enabled) fill = ControlPaint.Light(fill, 0.35f);
                else if (_hover && HoverBackColor != Color.Empty) fill = HoverBackColor;

                using (var brush = new SolidBrush(fill)) g.FillPath(brush, path);

                if (BorderThickness > 0 && BorderColor != Color.Transparent)
                {
                    Color border = Enabled ? BorderColor : ControlPaint.Light(BorderColor, 0.2f);
                    using (var pen = new Pen(border, BorderThickness)) g.DrawPath(pen, path);
                }

                // A fixed light gray was invisible on a lightened (pale) blue
                // primary button - use a medium gray that keeps contrast
                // against both a pale-blue and a white disabled background.
                Color textColor = Enabled ? ForeColor : Theme.DisabledInk;
                // NoPrefix: without it GDI treats "&" as a hotkey marker, so
                // "Join & start monitoring" renders as "Join _start
                // monitoring". Nothing here uses mnemonics.
                TextRenderer.DrawText(g, Text, Font, rect, textColor,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            }
        }
    }

    /// Wraps a plain TextBox to give it a rounded, bordered frame - WinForms'
    /// native TextBox can't draw rounded corners itself (it's a real Win32
    /// edit control), so this panel does the framing and the TextBox sits
    /// inside it borderless, matching its own background.
    internal sealed class RoundedInputPanel : Panel
    {
        public int CornerRadius { get; set; } = 10;
        public Color BorderColorNormal { get; set; } = Theme.Border;
        public Color BorderColorFocused { get; set; } = Theme.Brand;
        private const int HorizontalInset = 14;

        private bool _focused;

        /// The real, native edit control. Owned and positioned by this
        /// panel - a single-line TextBox ignores Height/Dock=Fill (Windows
        /// autosizes it to the font instead), so letting a caller Dock=Fill
        /// one in just stretches its HWND over the panel's own border
        /// strokes at the top/bottom edges and hides them. Centering it
        /// manually, inset from all four sides, keeps the border visible.
        public PromptTextBox Input { get; }

        /// Gray hint drawn inside the box while it's empty - the mockup's
        /// own input placeholders ("123 4567 8901", "......").
        public string Prompt
        {
            get { return Input.Prompt; }
            set { Input.Prompt = value; }
        }

        /// What the teacher actually typed, never the placeholder string.
        public string Value { get { return Input.Value; } }

        public RoundedInputPanel(bool isPassword = false)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                      ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.InputBg;

            Input = new PromptTextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = BackColor,
                Font = new Font("Segoe UI", 10f),
                MaskChar = isPassword ? '\u25cf' : '\0',
            };
            Input.GotFocus += (s, e) => { _focused = true; Invalidate(); };
            Input.LostFocus += (s, e) => { _focused = false; Invalidate(); };
            Controls.Add(Input);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            // Clip the panel itself to the rounded shape so anything inside
            // (just the background fill here) is cut off at the corners too.
            using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, Math.Max(Width, 1), Math.Max(Height, 1)), CornerRadius))
            {
                Region = new Region(path);
            }
            RepositionInput();
        }

        private void RepositionInput()
        {
            if (Input == null) return;
            Input.Width = Math.Max(Width - HorizontalInset * 2, 0);
            Input.Left = HorizontalInset;
            Input.Top = Math.Max((Height - Input.Height) / 2, 1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiPaint.RoundedRect(rect, CornerRadius))
            using (var pen = new Pen(_focused ? BorderColorFocused : BorderColorNormal, 1))
            {
                g.DrawPath(pen, path);
            }
        }
    }

    /// A pill-shaped on/off switch matching the mockup's toggle rows
    /// (Automation / Notifications cards in Settings.dc.html). Fires
    /// CheckedChanged when clicked; disabled toggles simply don't respond.
    internal sealed class ToggleSwitch : Control
    {
        public event EventHandler CheckedChanged;

        private bool _checked;
        public bool Checked
        {
            get => _checked;
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                CheckedChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public ToggleSwitch()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                      ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                      ControlStyles.SupportsTransparentBackColor, true);
            Size = new Size(38, 22);
            Cursor = Cursors.Hand;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (Enabled) Checked = !Checked;
        }

        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);

            Color track = _checked ? Theme.Brand : Theme.Border;
            if (!Enabled) track = ControlPaint.Light(track, 0.3f);

            var trackRect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiPaint.RoundedRect(trackRect, Height / 2))
            using (var brush = new SolidBrush(track))
            {
                g.FillPath(brush, path);
            }

            int thumbSize = Height - 6;
            int thumbX = _checked ? Width - thumbSize - 3 : 3;
            var thumbRect = new Rectangle(thumbX, 3, thumbSize, thumbSize);
            Color thumbColor = Enabled ? Color.White : Theme.HoverStrong;
            using (var brush = new SolidBrush(thumbColor))
            {
                g.FillEllipse(brush, thumbRect);
            }
        }
    }

    /// A two-option pill-shaped segmented picker (Light/Dark, English (US)/
    /// Indonesia in Settings.dc.html). Only ever has two options by design -
    /// nothing here needs more right now, and a fixed two-state control is
    /// simpler than a general one.
    internal sealed class SegmentedToggle : Control
    {
        public event EventHandler SelectedIndexChanged;

        private readonly string[] _labels;
        private int _selectedIndex;
        public int SelectedIndex
        {
            get => _selectedIndex;
            set
            {
                int clamped = Math.Max(0, Math.Min(1, value));
                if (_selectedIndex == clamped) return;
                _selectedIndex = clamped;
                Invalidate();
                SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public SegmentedToggle(string optionA, string optionB)
        {
            _labels = new[] { optionA, optionB };
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                      ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Segoe UI", 9f);
            Height = 34;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            var mouse = PointToClient(Cursor.Position);
            SelectedIndex = mouse.X < Width / 2 ? 0 : 1;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);

            var outer = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var outerPath = UiPaint.RoundedRect(outer, 9))
            {
                using (var bg = new SolidBrush(Theme.Hover)) g.FillPath(bg, outerPath);
                using (var border = new Pen(Theme.Border, 1)) g.DrawPath(border, outerPath);
            }

            int segW = Width / 2;
            var selRect = new Rectangle(_selectedIndex == 0 ? 2 : segW, 2, segW - (_selectedIndex == 0 ? 4 : 4), Height - 4);
            using (var selPath = UiPaint.RoundedRect(selRect, 7))
            using (var selBrush = new SolidBrush(Theme.Surface))
            {
                g.FillPath(selBrush, selPath);
            }

            for (int i = 0; i < 2; i++)
            {
                var textRect = new Rectangle(i * segW, 0, segW, Height);
                Color c = i == _selectedIndex ? Theme.Ink : Theme.Muted;
                var font = i == _selectedIndex ? new Font(Font, FontStyle.Bold) : Font;
                TextRenderer.DrawText(g, _labels[i], font, textRect, c,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
    }

    /// The loading screen's mascot, reproducing Main.dc.html's att-bounce
    /// keyframes exactly: a 1.3s ease-in-out loop that lifts the sprite and
    /// tilts it left, then right, at the quarter points. WinForms has no CSS
    /// animation engine, so this owner-draws the image under a translate +
    /// rotate transform driven by a timer.
    internal sealed class WigglingMascot : Control
    {
        // The mockup's own keyframe stops: time fraction, translateY, rotate.
        //   0%/100% -> 0px,   0deg
        //   25%     -> -6px, -4deg
        //   50%     -> -14px, 0deg
        //   75%     -> -6px, +4deg
        private static readonly double[] Stops = { 0.0, 0.25, 0.50, 0.75, 1.0 };
        private static readonly double[] ShiftY = { 0, -6, -14, -6, 0 };
        private static readonly double[] Spin = { 0, -4, 0, 4, 0 };
        private const double CycleMs = 1300;

        private readonly System.Windows.Forms.Timer _timer;
        private Image _image;
        private double _elapsedMs;

        public WigglingMascot()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            _timer = new System.Windows.Forms.Timer { Interval = 33 };
            _timer.Tick += (s, e) =>
            {
                _elapsedMs = (_elapsedMs + _timer.Interval) % CycleMs;
                Invalidate();
            };
        }

        public Image Image
        {
            get { return _image; }
            set { _image = value; Invalidate(); }
        }

        /// How much of the control the sprite fills. The loading screen
        /// leaves a margin so the tilt never clips; the header peek fills
        /// its box completely.
        public float FitFactor { get; set; } = 0.84f;

        /// Draw the sprite sitting on the control's bottom edge instead of
        /// centred - used for the one standing behind the status pill.
        public bool AlignBottom { get; set; }

        public void Start() { if (!_timer.Enabled) _timer.Start(); }
        public void Stop() { _timer.Stop(); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _timer.Dispose();
            base.Dispose(disposing);
        }

        /// Cosine ease, standing in for CSS ease-in-out between two stops so
        /// the sprite glides instead of snapping at each keyframe.
        private static double Ease(double p) { return (1 - Math.Cos(Math.PI * p)) / 2; }

        private void CurrentFrame(out double dy, out double angle)
        {
            double t = _elapsedMs / CycleMs;
            int i = 0;
            while (i < Stops.Length - 2 && t > Stops[i + 1]) i++;
            double span = Stops[i + 1] - Stops[i];
            double p = span <= 0 ? 0 : Ease((t - Stops[i]) / span);
            dy = ShiftY[i] + (ShiftY[i + 1] - ShiftY[i]) * p;
            angle = Spin[i] + (Spin[i + 1] - Spin[i]) * p;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Surface))
                g.FillRectangle(b, ClientRectangle);
            if (_image == null) return;

            double dy, angle;
            CurrentFrame(out dy, out angle);

            // The mascot is pixel art - keep the hard edges instead of
            // letting the scaler smudge them.
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.None;

            var saved = g.Save();
            g.TranslateTransform(Width / 2f, Height / 2f + (float)dy);
            g.RotateTransform((float)angle);

            // Fit to the control, preserving the sprite's own aspect ratio
            // (the old version squared the box off, which squashed a wide
            // sprite into a letterboxed blob).
            float scale = Math.Min(Width * FitFactor / _image.Width, Height * FitFactor / _image.Height);
            float w = _image.Width * scale, h = _image.Height * scale;
            float offsetY = AlignBottom ? (Height - h) / 2f : 0f;
            g.DrawImage(_image, -w / 2f, -h / 2f + offsetY, w, h);
            g.Restore(saved);
        }
    }

    internal enum NavIcon { Log, Monitor, Settings }

    /// One icon button in the left sidebar. Draws the shapes from the
    /// mockup's own inline SVGs (2x2 grid, bar chart, gear) with GDI+ rather
    /// than leaning on a glyph font, which renders inconsistently across
    /// Windows versions.
    internal sealed class NavIconButton : Control
    {
        public NavIcon Icon { get; set; }

        private bool _active;
        private bool _hover;

        public bool Active
        {
            get { return _active; }
            set { _active = value; Invalidate(); }
        }

        public NavIconButton(NavIcon icon)
        {
            Icon = icon;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Size = new Size(40, 40);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Surface))
                g.FillRectangle(b, ClientRectangle);

            bool fill = _active || (_hover && Enabled);
            if (fill)
            {
                Color bg = _active ? Theme.SelectedWash : Theme.HoverStrong;
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                using (var brush = new SolidBrush(bg))
                    g.FillPath(brush, path);
            }

            Color stroke = !Enabled
                ? Theme.Border
                : _active ? Theme.Brand : Theme.Muted;

            // The mockup draws these on a 24x24 viewBox at 18px in a 40px
            // button; keeping that ratio lets the sidebar grow without the
            // glyphs staying stranded at their original size.
            float size = Math.Max(14f, Math.Min(Width, Height) * 0.45f);
            float k = size / 24f;
            float ox = (Width - size) / 2f;
            float oy = (Height - size) / 2f;

            using (var pen = new Pen(stroke, 2f * k * 1.33f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                if (Icon == NavIcon.Log)
                {
                    DrawRoundedSquare(g, pen, ox + 3 * k, oy + 3 * k, 7 * k);
                    DrawRoundedSquare(g, pen, ox + 14 * k, oy + 3 * k, 7 * k);
                    DrawRoundedSquare(g, pen, ox + 3 * k, oy + 14 * k, 7 * k);
                    DrawRoundedSquare(g, pen, ox + 14 * k, oy + 14 * k, 7 * k);
                }
                else if (Icon == NavIcon.Monitor)
                {
                    // M3 3v18h18, then the three bars.
                    g.DrawLines(pen, new[]
                    {
                        new PointF(ox + 3 * k, oy + 3 * k),
                        new PointF(ox + 3 * k, oy + 21 * k),
                        new PointF(ox + 21 * k, oy + 21 * k),
                    });
                    g.DrawLine(pen, ox + 18 * k, oy + 17 * k, ox + 18 * k, oy + 9 * k);
                    g.DrawLine(pen, ox + 13 * k, oy + 17 * k, ox + 13 * k, oy + 5 * k);
                    g.DrawLine(pen, ox + 8 * k, oy + 17 * k, ox + 8 * k, oy + 14 * k);
                }
                else
                {
                    // A real cog outline: alternating outer/inner radius
                    // points make the teeth, plus a hub circle. (An earlier
                    // version drew radial ticks around a circle, which read
                    // as a lightbulb rather than a gear.)
                    float cx = ox + 12 * k, cy = oy + 12 * k;
                    const int teeth = 7;
                    float rOut = 10.2f * k, rIn = 7.4f * k, hub = 3.1f * k;
                    var pts = new PointF[teeth * 4];
                    double step = Math.PI * 2 / teeth;
                    for (int i = 0; i < teeth; i++)
                    {
                        double a0 = i * step - Math.PI / 2;
                        pts[i * 4 + 0] = Polar(cx, cy, rIn, a0);
                        pts[i * 4 + 1] = Polar(cx, cy, rOut, a0 + step * 0.16);
                        pts[i * 4 + 2] = Polar(cx, cy, rOut, a0 + step * 0.34);
                        pts[i * 4 + 3] = Polar(cx, cy, rIn, a0 + step * 0.50);
                    }
                    g.DrawPolygon(pen, pts);
                    g.DrawEllipse(pen, cx - hub, cy - hub, hub * 2, hub * 2);
                }
            }
        }

        private static PointF Polar(float cx, float cy, float r, double angle)
        {
            return new PointF(cx + (float)(Math.Cos(angle) * r), cy + (float)(Math.Sin(angle) * r));
        }

        private static void DrawRoundedSquare(Graphics g, Pen pen, float x, float y, float side)
        {
            using (var path = UiPaint.RoundedRect(
                new Rectangle((int)Math.Round(x), (int)Math.Round(y), (int)Math.Round(side), (int)Math.Round(side)), 2))
                g.DrawPath(pen, path);
        }
    }

    /// .NET Framework 4.8's TextBox has no PlaceholderText - that arrived in
    /// a later WinForms - so this fakes it: a gray prompt while the box is
    /// empty and unfocused, cleared on focus, restored on blur. Read Value,
    /// not Text, to get what the teacher actually typed.
    internal sealed class PromptTextBox : TextBox
    {
        private string _prompt = "";
        private bool _showing;

        public Color PromptColor { get; set; } = Theme.Muted;
        public Color ValueColor { get; set; } = Theme.Ink;

        /// Set for password fields. The mask has to come off while the gray
        /// placeholder is showing, otherwise the hint renders as dots too.
        public char MaskChar { get; set; } = '\0';

        public string Prompt
        {
            get { return _prompt; }
            set
            {
                _prompt = value ?? "";
                if (!Focused && TextLength == 0) ShowPrompt();
            }
        }

        /// What the teacher actually typed - empty while the prompt shows.
        public string Value { get { return _showing ? "" : Text; } }

        public PromptTextBox()
        {
            GotFocus += (s, e) => { if (_showing) ClearPrompt(); };
            LostFocus += (s, e) => { if (TextLength == 0) ShowPrompt(); };
        }

        private void ShowPrompt()
        {
            _showing = true;
            if (MaskChar != '\0') PasswordChar = '\0';
            ForeColor = PromptColor;
            Text = _prompt;
        }

        private void ClearPrompt()
        {
            _showing = false;
            if (MaskChar != '\0') PasswordChar = MaskChar;
            ForeColor = ValueColor;
            Text = "";
        }

        /// Re-applies PromptColor/ValueColor after a theme switch, without
        /// disturbing whichever state the box is in.
        public void RefreshColors() { ForeColor = _showing ? PromptColor : ValueColor; }

        /// Back to the empty/prompt state after the value has been consumed.
        public void ResetToPrompt()
        {
            if (Focused) ClearPrompt(); else ShowPrompt();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (!Focused && TextLength == 0) ShowPrompt();
        }
    }

    /// A rounded picker matching the design's select control - the native
    /// ComboBox draws a hard square box with a system arrow, which sits
    /// badly next to the rounded toggles and segmented pickers around it.
    /// Clicking opens a plain menu of the items.
    internal sealed class RoundedSelect : Control
    {
        public event EventHandler SelectedIndexChanged;

        private readonly List<string> _items = new List<string>();
        private int _selectedIndex = -1;
        private bool _hover;

        public int CornerRadius { get; set; } = 9;
        public Color BorderColor { get; set; } = Theme.Border;
        public Color FillColor { get; set; } = Theme.Surface;
        public Color HoverFillColor { get; set; } = Theme.Hover;

        public RoundedSelect()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Size = new Size(190, 34);
            Font = new Font("Segoe UI", 9f);
            ForeColor = Theme.Ink;
        }

        public void SetItems(string[] items)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            if (_selectedIndex >= _items.Count) _selectedIndex = _items.Count - 1;
            Invalidate();
        }

        public int SelectedIndex
        {
            get { return _selectedIndex; }
            set
            {
                int next = value < 0 ? -1 : Math.Min(value, _items.Count - 1);
                if (next == _selectedIndex) return;
                _selectedIndex = next;
                Invalidate();
                var h = SelectedIndexChanged;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        public string SelectedItem
        {
            get { return _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null; }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            if (_items.Count == 0) return;

            // Built fresh per click, which is also what keeps it in step
            // with the current theme. System render mode is the one that
            // honours BackColor on a drop-down; the default professional
            // renderer would paint its own light chrome around dark items.
            var menu = new ContextMenuStrip
            {
                Font = Font,
                ShowImageMargin = false,
                RenderMode = ToolStripRenderMode.System,
                BackColor = Theme.Surface,
                ForeColor = Theme.Ink,
            };
            for (int i = 0; i < _items.Count; i++)
            {
                int index = i;
                var entry = new ToolStripMenuItem(_items[i]);
                entry.Checked = index == _selectedIndex;
                entry.BackColor = Theme.Surface;
                entry.ForeColor = Theme.Ink;
                entry.Click += (s, args) => SelectedIndex = index;
                menu.Items.Add(entry);
            }
            menu.Show(this, new Point(0, Height + 2));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (var b = new SolidBrush(Parent != null ? Parent.BackColor : Theme.Surface))
                g.FillRectangle(b, ClientRectangle);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiPaint.RoundedRect(rect, CornerRadius))
            using (var fill = new SolidBrush(Enabled ? (_hover ? HoverFillColor : FillColor) : Theme.HoverStrong))
            using (var pen = new Pen(BorderColor, 1))
            {
                g.FillPath(fill, path);
                g.DrawPath(pen, path);
            }

            string text = SelectedItem ?? "";
            Color textColor = Enabled ? ForeColor : Theme.DisabledInk;
            TextRenderer.DrawText(g, text, Font,
                new Rectangle(14, 0, Width - 44, Height), textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);

            // Chevron, matching the design's caret rather than the system arrow.
            using (var pen = new Pen(Theme.Muted, 1.6f))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                float cx = Width - 20, cy = Height / 2f - 1.5f;
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - 4.5f, cy - 1f),
                    new PointF(cx, cy + 3.5f),
                    new PointF(cx + 4.5f, cy - 1f),
                });
            }
        }
    }

    /// Every size in this app is written in design units - the pixels the
    /// mockup was drawn at, which assume 96 DPI. Now that the app declares
    /// itself DPI-aware (app.manifest) Windows no longer stretches the
    /// window on a scaled display, so those units have to be multiplied up
    /// by hand to stay the same physical size.
    ///
    /// Font point sizes are already DPI-independent and must NOT be scaled
    /// by this - only pixel bounds.
    internal static class Dpi
    {
        public static float Scale(Control control)
        {
            if (control == null) return 1f;
            try { return Math.Max(1f, control.DeviceDpi / 96f); }
            catch { return 1f; }
        }
    }
}
