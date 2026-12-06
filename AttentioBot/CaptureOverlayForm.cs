// The small, draggable, always-on-top "capture overlay" the app shows in
// place of the main window once the teacher clicks Start Capture - matches
// CaptureOverlay.dc.html: a white rounded panel with the mascot + an online
// dot, a live counter, and equal-size rounded-square Pause/Play buttons.
//
// This form owns none of the actual capture/vision/classify logic - it just
// raises PlayClicked, and MainForm (which already has CapturePerStudent/
// DoRunVision/DoClassify) runs the real pipeline and reports back via
// IncrementCounter(). Keeping it this way means the overlay has no idea
// about Rust, Zoom, or Gemini at all - it's just a remote control.
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Attentio
{
    public sealed class CaptureOverlayForm : Form
    {
        /// Fired when the teacher presses Play while not paused. MainForm
        /// should run one full capture cycle and call IncrementCounter()
        /// (or SetBusy(false) on failure) when it's done.
        public event EventHandler PlayClicked;

        /// Fired when the teacher double-clicks the widget to bring the
        /// full dashboard back - there's no other way back from this small
        /// window, so this is the documented escape hatch.
        public event EventHandler RestoreRequested;

        /// Corner radius, shared by the card's own paint and the window
        /// region that clips it - they have to agree or you get two
        /// rounded outlines slightly out of register.
        // CaptureOverlay.dc.html draws this at 74x258 with 50px buttons and
        // a 22px radius. Deliberately below that: on a real screen the
        // design's size reads as a bulky block sitting over Zoom, and this
        // widget is glanced at, not worked in. Everything below is derived
        // from ItemSize so the proportions stay right if it moves again.
        private const int CardRadius = 12;

        /// CardRadius in real pixels for this display.
        private int ScaledRadius
        {
            get { return (int)Math.Round(CardRadius * Dpi.Scale(this)); }
        }

        private Panel _pnlCounter;
        private RoundedButton _btnStop;
        private RoundedButton _btnPlay;
        private Panel _onlineDot;

        private int _count;
        private bool _busy;

        private Point _dragStart;
        private bool _dragging;

        public CaptureOverlayForm()
        {
            BuildUi();
        }

        private void BuildUi()
        {
            FormBorderStyle = FormBorderStyle.None;
            // Keeps Attentio in the taskbar while the main window is
            // hidden - otherwise the app drops out of it entirely for the
            // whole capture session and Zoom is the only thing left to
            // click on.
            ShowInTaskbar = true;
            Text = "Attentio";
            TopMost = true;
            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio.ico");
            if (File.Exists(iconPath))
            {
                try { Icon = new System.Drawing.Icon(iconPath); } catch { /* fall back to the default icon */ }
            }
            StartPosition = FormStartPosition.Manual;
            BackColor = Theme.Surface;
            // Nothing here is laid out from the font, and font-based auto
            // scaling would resize the form out from under the hand-placed
            // column below.
            AutoScaleMode = AutoScaleMode.None;
            MinimumSize = new Size(1, 1);

            // Laid out like CaptureOverlay.dc.html: 12px side padding
            // around a single 44px column, stacked drag handle / mascot /
            // counter / stop / capture.
            float d = Dpi.Scale(this);
            Func<float, int> P = v => (int)Math.Round(v * d);

            int pad = P(8);
            int item = P(36);
            int gap = P(6);
            int counterH = P(20);
            int barW = P(12);
            int barH = Math.Max(1, P(3));
            int barGap = Math.Max(1, P(2));
            Width = item + pad * 2;

            int y = pad;
            int handleTop = y;
            y += barH * 2 + barGap + gap;   // two bars with a gap between
            int mascotTop = y;
            y += item + gap;
            int counterTop = y;
            y += counterH + gap;
            int stopTop = y;
            y += item + gap;
            int playTop = y;
            y += item + pad;
            Height = y;

            var screen = Screen.PrimaryScreen.WorkingArea;
            Location = new Point(screen.Right - Width - P(24), screen.Bottom - Height - P(24));

            // Docked, so it can never end up a different size from the
            // window - that mismatch was drawing a second rounded outline
            // inside the widget's edge.
            var card = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
            card.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
                using (var path = UiPaint.RoundedRect(rect, ScaledRadius))
                {
                    using (var bg = new SolidBrush(Theme.Surface)) g.FillPath(bg, path);
                    using (var pen = new Pen(Theme.BorderSoft, 1)) g.DrawPath(pen, path);
                }

                // Drag handle - the pair of short bars from the design.
                using (var bar = new SolidBrush(Theme.Border))
                {
                    int barX = (card.Width - barW) / 2;
                    g.FillRectangle(bar, barX, handleTop, barW, barH);
                    g.FillRectangle(bar, barX, handleTop + barH + barGap, barW, barH);
                }
            };
            card.MouseDown += Card_MouseDown;
            card.MouseMove += Card_MouseMove;
            card.MouseUp += Card_MouseUp;
            card.DoubleClick += (s, e) => RestoreRequested?.Invoke(this, EventArgs.Empty);

            // --- Mascot box ---------------------------------------------
            var mascotBox = new Panel { Left = pad, Top = mascotTop, Width = item, Height = item, BackColor = Theme.Surface };
            mascotBox.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, mascotBox.Width - 1, mascotBox.Height - 1);
                using (var path = UiPaint.RoundedRect(rect, (int)Math.Round(item * 0.25)))
                using (var pen = new Pen(Theme.BorderSoft, 1))
                    e.Graphics.DrawPath(pen, path);
            };
            Image sprite = LoadOverlayMascot();
            if (sprite != null)
            {
                int spriteW = (int)Math.Round(item * 0.78);
                int spriteH = (int)Math.Round(item * 0.52);
                mascotBox.Controls.Add(new WigglingMascot
                {
                    Left = (item - spriteW) / 2,
                    Top = (int)Math.Round(item * 0.25),
                    Width = spriteW,
                    Height = spriteH,
                    Image = sprite,
                    FitFactor = 1f,
                });
            }

            // Sits on the card rather than inside the mascot box, so it can
            // straddle the box's top-right corner instead of being clipped
            // by it. Green means Attentio is still running behind whatever
            // you're looking at.
            int dotSize = (int)Math.Round(item * 0.25);
            _onlineDot = new Panel
            {
                Left = mascotBox.Left + mascotBox.Width - (int)Math.Round(dotSize * 0.55),
                Top = mascotBox.Top - (int)Math.Round(dotSize * 0.27),
                Width = dotSize, Height = dotSize,
                BackColor = Theme.Surface,
            };
            _onlineDot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int size = _onlineDot.Width - 1;
                using (var ring = new SolidBrush(Theme.Surface)) e.Graphics.FillEllipse(ring, 0, 0, size, size);
                using (var dot = new SolidBrush(Theme.Good))
                    e.Graphics.FillEllipse(dot, size / 5f, size / 5f, size * 0.6f, size * 0.6f);
            };

            // --- Counter, in its own gray pill ---------------------------
            // Drawn rather than a Label: a Label's opaque background would
            // paint a white box straight over the pill behind it.
            _pnlCounter = new Panel { Left = pad, Top = counterTop, Width = item, Height = counterH, BackColor = Theme.Surface };
            _pnlCounter.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                string text = _count.ToString();
                using (var font = new Font("Segoe UI", 9f, FontStyle.Bold))
                {
                    int w = Math.Min(_pnlCounter.Width,
                        Math.Max((int)Math.Round(_pnlCounter.Width * 0.78),
                                 TextRenderer.MeasureText(g, text, font).Width + P(12)));
                    var rect = new Rectangle((_pnlCounter.Width - w) / 2, 0, w - 1, _pnlCounter.Height - 1);
                    using (var path = UiPaint.RoundedRect(rect, 999))
                    using (var bg = new SolidBrush(Theme.SurfaceAlt))
                        g.FillPath(bg, path);
                    TextRenderer.DrawText(g, text, font, rect, Theme.Ink,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }
            };

            // --- Stop (red) / Capture (blue) -----------------------------
            // Red ends the capture session and brings the full app window
            // back - there's no other way back from the widget except the
            // double-click shortcut.
            _btnStop = new RoundedButton
            {
                Text = "\u25a0",
                Left = pad, Top = stopTop, Width = item, Height = item,
                CornerRadius = (int)Math.Round(item * 0.25),
                DesignBackColor = Theme.Danger,
                HoverBackColor = Theme.DangerHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f),
            };
            _btnStop.Click += (s, e) => { var h = RestoreRequested; if (h != null) h(this, EventArgs.Empty); };

            _btnPlay = new RoundedButton
            {
                Text = "\u25b6",
                Left = pad, Top = playTop, Width = item, Height = item,
                CornerRadius = (int)Math.Round(item * 0.25),
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f),
            };
            _btnPlay.Click += BtnPlay_Click;

            card.Controls.Add(_onlineDot);
            card.Controls.Add(mascotBox);
            card.Controls.Add(_pnlCounter);
            card.Controls.Add(_btnStop);
            card.Controls.Add(_btnPlay);
            Controls.Add(card);
        }

        // Windows refuses to make a top-level window narrower than
        // SM_CXMIN - about 136px - however small you set Width. That is why
        // this widget kept coming out roughly 2.8x wider than the column
        // inside it, with a slab of empty white to the right of the
        // buttons: the controls were the right size all along, the window
        // around them was being clamped. WM_GETMINMAXINFO is the only way
        // to lower that floor.
        private const int WM_GETMINMAXINFO = 0x0024;

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public Point Reserved;
            public Point MaxSize;
            public Point MaxPosition;
            public Point MinTrackSize;
            public Point MaxTrackSize;
        }

        protected override void WndProc(ref Message m)
        {
            // Base first, so WinForms fills in its own defaults (including
            // MinimumSize) and we only lower the floor afterwards.
            base.WndProc(ref m);
            if (m.Msg != WM_GETMINMAXINFO || m.LParam == IntPtr.Zero) return;

            var info = (MINMAXINFO)Marshal.PtrToStructure(m.LParam, typeof(MINMAXINFO));
            info.MinTrackSize = new Point(1, 1);
            Marshal.StructureToPtr(info, m.LParam, false);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            TaskbarIdentity.Apply(this);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, Math.Max(Width, 1), Math.Max(Height, 1)), ScaledRadius))
                Region = new Region(path);
        }

        private void BtnPlay_Click(object sender, EventArgs e)
        {
            if (_busy) return;
            _busy = true;
            _btnPlay.Enabled = false;
            PlayClicked?.Invoke(this, EventArgs.Empty);
        }

        private static Image LoadOverlayMascot()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets");
            foreach (string name in new[] { "attentio_capture.png", "attentio_mascot.png", "attentio_logo.png" })
            {
                string path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                try { return Image.FromFile(path); } catch { /* try the next one */ }
            }
            return null;
        }

        /// Called by MainForm once a capture cycle it started (in response
        /// to PlayClicked) finishes.
        public void NotifyCycleComplete(bool success)
        {
            if (InvokeRequired) { Invoke(new Action(() => NotifyCycleComplete(success))); return; }
            _busy = false;
            if (success)
            {
                _count++;
                _pnlCounter.Invalidate();
            }
            _btnPlay.Enabled = true;
        }

        private void Card_MouseDown(object sender, MouseEventArgs e)
        {
            _dragging = true;
            _dragStart = e.Location;
        }

        private void Card_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Location = new Point(Location.X + e.X - _dragStart.X, Location.Y + e.Y - _dragStart.Y);
        }

        private void Card_MouseUp(object sender, MouseEventArgs e)
        {
            _dragging = false;
        }
    }
}
