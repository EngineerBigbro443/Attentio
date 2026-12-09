// The real in-meeting dashboard: sidebar nav + a slide-card grid fed by
// actual Classify results + a click-to-expand detail panel. Matches
// InMeeting.dc.html's structure. This is only ever shown once the teacher
// has actually joined a meeting - the pre-join screen in MainForm.BuildUi()
// covers Menu.dc.html instead, which has no sidebar at all.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Attentio
{
    /// One completed Classify result, turned into a dashboard "slide".
    internal sealed class SlideRecord
    {
        public int Id;
        public DateTime CapturedAt;
        public Dictionary<string, int> Counts;

        /// Which slide segment this capture belongs to - one span of the
        /// lecture between the teacher pressing play and pressing pause.
        /// 0 means it was taken outside a segment (a single manual capture).
        public int SegmentId;

        /// Per-student results for this capture. Empty on sessions saved
        /// before attribution existed, which is why Counts is still the
        /// thing the cards are drawn from rather than being recomputed
        /// from this list.
        public List<StudentObservation> Students = new List<StudentObservation>();

        /// Set only on a board-level slide: every capture ("take") that
        /// was taken while that slide was up, oldest first. A slide made
        /// from a one-off manual capture holds just that one take.
        public List<SlideRecord> Takes;

        public int Total => Counts == null ? 0 : Counts.Values.Sum();

        /// Rebuilds a board-level slide's Counts and CapturedAt from its
        /// takes, after a new take has been added to it.
        public void Aggregate()
        {
            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (Takes != null)
            {
                foreach (var take in Takes)
                {
                    if (take.Counts == null) continue;
                    foreach (var kv in take.Counts)
                    {
                        int existing;
                        totals[kv.Key] = totals.TryGetValue(kv.Key, out existing) ? existing + kv.Value : kv.Value;
                    }
                }
                if (Takes.Count > 0) CapturedAt = Takes.Max(t => t.CapturedAt);
            }
            Counts = totals;
        }

        public KeyValuePair<string, int> Dominant
        {
            get
            {
                if (Counts == null || Counts.Count == 0) return new KeyValuePair<string, int>("unclear", 0);
                KeyValuePair<string, int> best = default;
                bool any = false;
                foreach (var kv in Counts)
                {
                    if (!any || kv.Value > best.Value) { best = kv; any = true; }
                }
                return best;
            }
        }
    }

    /// Dot / background / text colors for one expression class.
    internal sealed class EmotionStyle
    {
        public Color Dot;
        public Color Bg;
        public Color Text;
    }

    /// Colors for the vision pipeline's label taxonomy (attentio_vision's
    /// class list: focus/neutral/confused/bored/sleepy/yawning/unclear).
    /// These are copied verbatim from the CATEGORY map in
    /// InMeeting.dc.html's own script block - the design does define a
    /// color, a tint and a text shade per label, so none of this is
    /// invented here.
    internal static class EmotionPalette
    {
        public static readonly Dictionary<string, EmotionStyle> Styles = new Dictionary<string, EmotionStyle>(StringComparer.OrdinalIgnoreCase)
        {
            { "focus",    new EmotionStyle { Dot = Color.FromArgb(0x3B, 0x82, 0xF6), Bg = Color.FromArgb(0xEF, 0xF6, 0xFF), Text = Color.FromArgb(0x1D, 0x4E, 0xD8) } },
            { "neutral",  new EmotionStyle { Dot = Color.FromArgb(0x9A, 0xA1, 0xAB), Bg = Color.FromArgb(0xF3, 0xF4, 0xF6), Text = Color.FromArgb(0x37, 0x41, 0x51) } },
            { "confused", new EmotionStyle { Dot = Color.FromArgb(0x8B, 0x5C, 0xF6), Bg = Color.FromArgb(0xF5, 0xF3, 0xFF), Text = Color.FromArgb(0x6D, 0x28, 0xD9) } },
            { "bored",    new EmotionStyle { Dot = Color.FromArgb(0xF5, 0x9E, 0x0B), Bg = Color.FromArgb(0xFF, 0xFB, 0xEB), Text = Color.FromArgb(0x92, 0x40, 0x0E) } },
            { "sleepy",   new EmotionStyle { Dot = Color.FromArgb(0x14, 0xB8, 0xA6), Bg = Color.FromArgb(0xF0, 0xFD, 0xFA), Text = Color.FromArgb(0x0F, 0x76, 0x6E) } },
            { "yawning",  new EmotionStyle { Dot = Color.FromArgb(0xF4, 0x3F, 0x5E), Bg = Color.FromArgb(0xFF, 0xF1, 0xF2), Text = Color.FromArgb(0xBE, 0x12, 0x3C) } },
            { "unclear",  new EmotionStyle { Dot = Color.FromArgb(0xD1, 0xD5, 0xDB), Bg = Color.FromArgb(0xFA, 0xFA, 0xFA), Text = Color.FromArgb(0x6B, 0x72, 0x80) } },
            // Not one of the model's expression classes - this one comes
            // from the Zoom SDK. Deliberately the only slate in the set,
            // so a glance at a card separates "we could not read them"
            // from "they were not on camera at all".
            { "offcam",   new EmotionStyle { Dot = Color.FromArgb(0x64, 0x74, 0x8B), Bg = Color.FromArgb(0xF1, 0xF5, 0xF9), Text = Color.FromArgb(0x33, 0x41, 0x55) } },
        };

        /// The stacked-bar segment order from the same script block, so a
        /// card's bar always reads in the same left-to-right order rather
        /// than reshuffling per capture.
        public static readonly string[] Order =
            { "focus", "neutral", "confused", "bored", "sleepy", "yawning", "unclear", "offcam" };

        private static readonly EmotionStyle Fallback = new EmotionStyle
        {
            Dot = Color.FromArgb(0x9A, 0xA1, 0xAB),
            Bg = Color.FromArgb(0xF3, 0xF4, 0xF6),
            Text = Color.FromArgb(0x37, 0x41, 0x51),
        };

        /// Dark equivalents, derived once on first use. The design only
        /// specifies the Light tint and text shade per label, so Dark keeps
        /// each label's dot colour (that is the identity - blue is focus,
        /// amber is bored) and rebuilds the other two around it: the tint
        /// becomes a wash of the dot into the card, the text a lightened
        /// dot. Dropping #eff6ff onto a dark card would glare, and the
        /// dark text shades would vanish into it.
        private static Dictionary<string, EmotionStyle> _dark;

        private static EmotionStyle Darken(EmotionStyle s)
        {
            return new EmotionStyle
            {
                Dot = s.Dot,
                Bg = Theme.Mix(Theme.Surface, s.Dot, 0.22f),
                Text = Theme.Lighten(s.Dot, 0.45f),
            };
        }

        public static EmotionStyle Style(string label)
        {
            EmotionStyle s;
            if (!Styles.TryGetValue(label ?? "", out s)) s = Fallback;
            if (!Theme.IsDark) return s;

            // Rebuilt whenever the palette moved under it, since the wash
            // is mixed against Theme.Surface.
            if (_dark == null || _darkSurface != Theme.Surface.ToArgb())
            {
                var built = new Dictionary<string, EmotionStyle>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in Styles) built[pair.Key] = Darken(pair.Value);
                _darkSurface = Theme.Surface.ToArgb();
                _darkFallback = Darken(Fallback);
                _dark = built;
            }

            EmotionStyle d;
            return _dark.TryGetValue(label ?? "", out d) ? d : _darkFallback;
        }

        private static int _darkSurface;
        private static EmotionStyle _darkFallback;

        public static Color For(string label) => Style(label).Dot;

        /// What the teacher reads for a label. The dictionary keys above
        /// are attentio_vision's own class names and stay English - they
        /// are data, and renaming them would break every saved session.
        private static readonly Dictionary<string, string> Bahasa = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "focus", "Fokus" },
            { "neutral", "Netral" },
            { "confused", "Bingung" },
            { "bored", "Bosan" },
            { "sleepy", "Mengantuk" },
            { "yawning", "Menguap" },
            { "unclear", "Tidak jelas" },
            { "offcam", "Kamera mati" },
        };

        public static string Label(string key)
        {
            string id;
            if (Loc.Indonesian && Bahasa.TryGetValue(key ?? "", out id)) return id;
            // The one key that isn't a readable word on its own.
            if (string.Equals(key, "offcam", StringComparison.OrdinalIgnoreCase)) return "Off cam";
            return Capitalize(key);
        }

        public static string Capitalize(string s) =>
            string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1);
    }

    /// One card in the dashboard's grid - dominant expression plus a
    /// stacked bar of every class' share, matching InMeeting.dc.html's
    /// .att-slide-card. Everything inside is laid out from UiScale so the
    /// card survives both window scaling and high-DPI displays.
    internal sealed class SlideCard : Panel
    {
        public SlideRecord Record { get; }
        public event EventHandler Picked;

        /// Faded back while the slide-detail panel is open, standing in for
        /// the design's blurred backdrop.
        public bool Dimmed { get; set; }

        /// Shared with the rest of the dashboard (window growth x DPI).
        public float UiScale { get; set; } = 1f;

        /// Live sessions count up from the capture ("12s ago"); a replayed
        /// session shows the clock time it was actually taken at, since
        /// "12s ago" would be a lie about a meeting from last week.
        public bool RelativeTime { get; set; }

        private int P(float v) { return (int)Math.Round(v * UiScale); }

        private Color Fade(Color c)
        {
            if (!Dimmed) return c;
            return Color.FromArgb(
                (int)(c.R + (255 - c.R) * 0.62),
                (int)(c.G + (255 - c.G) * 0.62),
                (int)(c.B + (255 - c.B) * 0.62));
        }

        public SlideCard(SlideRecord record)
        {
            Record = record;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                      ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Size = new Size(212, 92);
            Margin = new Padding(6);
        }

        protected override void OnClick(EventArgs e) { base.OnClick(e); Picked?.Invoke(this, EventArgs.Empty); }

        private string TimeText()
        {
            if (!RelativeTime) return Record.CapturedAt.ToString("HH:mm:ss");
            int secs = Math.Max(0, (int)(DateTime.Now - Record.CapturedAt).TotalSeconds);
            if (secs < 60) return secs + Loc.T("s ago", " dtk lalu");
            if (secs < 3600) return (secs / 60) + Loc.T("m ago", " mnt lalu");
            return (secs / 3600) + Loc.T("h ago", " jam lalu");
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Theme.Surface);

            var rect = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var path = UiPaint.RoundedRect(rect, P(14)))
            {
                using (var bg = new SolidBrush(Theme.Surface)) g.FillPath(bg, path);
                using (var pen = new Pen(Fade(Theme.BorderSoft), 1)) g.DrawPath(pen, path);
            }

            var dominant = Record.Dominant;
            Color domColor = Fade(EmotionPalette.For(dominant.Key));
            int pct = Record.Total > 0 ? (int)Math.Round(dominant.Value * 100.0 / Record.Total) : 0;

            int padX = P(16);
            int timeW = P(64);

            using (var titleFont = new Font("Segoe UI", 8.5f * UiScale, FontStyle.Bold))
            using (var timeFont = new Font("Segoe UI", 7f * UiScale))
            using (var domFont = new Font("Segoe UI", 9f * UiScale, FontStyle.Bold))
            using (var pctFont = new Font("Segoe UI", 8.5f * UiScale))
            {
                // "Slide 01", zero-padded like the design.
                TextRenderer.DrawText(g, "Slide " + Record.Id.ToString("00"), titleFont,
                    new Rectangle(padX, P(13), Width - padX * 2 - timeW, P(16)),
                    Fade(Theme.Ink),
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, TimeText(), timeFont,
                    new Rectangle(Width - padX - timeW, P(14), timeW, P(14)),
                    Fade(Theme.Muted),
                    TextFormatFlags.Right | TextFormatFlags.NoPrefix);

                int dot = P(8);
                using (var dotBrush = new SolidBrush(domColor))
                    g.FillEllipse(dotBrush, padX, P(42), dot, dot);

                string label = EmotionPalette.Label(dominant.Key);
                Size labelSize = TextRenderer.MeasureText(g, label, domFont);
                int labelLeft = padX + dot + P(7);
                TextRenderer.DrawText(g, label, domFont,
                    new Rectangle(labelLeft, P(38), Width - labelLeft - padX, P(18)),
                    Fade(Theme.Ink),
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, pct + "%", pctFont,
                    new Rectangle(labelLeft + labelSize.Width + P(4), P(39), P(52), P(16)),
                    Fade(Theme.Muted),
                    TextFormatFlags.Left | TextFormatFlags.NoPrefix);

                // Stacked share bar, in the design's fixed class order so it
                // doesn't reshuffle between captures.
                int barY = P(68), barH = P(6), barW = Width - padX * 2;
                using (var clip = UiPaint.RoundedRect(new Rectangle(padX, barY, barW, barH), barH / 2))
                {
                    var saved = g.Clip;
                    g.SetClip(clip);
                    if (Record.Total > 0)
                    {
                        int x = padX;
                        foreach (string key in EmotionPalette.Order)
                        {
                            int count;
                            if (!Record.Counts.TryGetValue(key, out count) || count <= 0) continue;
                            int segW = (int)Math.Round(count * (double)barW / Record.Total);
                            if (segW <= 0) continue;
                            using (var b = new SolidBrush(Fade(EmotionPalette.For(key))))
                                g.FillRectangle(b, x, barY, segW, barH);
                            x += segW;
                        }
                        // Round off any leftover pixel from the division.
                        if (x < padX + barW)
                        {
                            using (var b = new SolidBrush(Fade(EmotionPalette.For(dominant.Key))))
                                g.FillRectangle(b, x, barY, padX + barW - x, barH);
                        }
                    }
                    else
                    {
                        using (var b = new SolidBrush(Fade(Theme.BorderSoft)))
                            g.FillRectangle(b, padX, barY, barW, barH);
                    }
                    g.Clip = saved;
                }
            }
        }
    }

    /// The left icon sidebar shared by the log, dashboard and detail
    /// screens (InMeeting.dc.html / EvaluationLog.dc.html / Settings.dc.html).
    /// All three icons are live now: Log and Monitor switch screens, the
    /// gear opens Settings.
    internal sealed class SidebarNav : Panel
    {
        public event EventHandler LogClicked;
        public event EventHandler MonitorClicked;
        public event EventHandler SettingsClicked;

        private readonly NavIconButton _btnLog;
        private readonly NavIconButton _btnMonitor;
        private readonly NavIconButton _btnSettings;
        private readonly Panel _dot;
        private readonly ToolTip _tips = new ToolTip();
        private bool _connected;

        public SidebarNav()
        {
            Width = 84;
            Dock = DockStyle.Left;
            BackColor = Theme.Surface;
            Paint += (s, e) =>
            {
                using (var pen = new Pen(Theme.Divider))
                    e.Graphics.DrawLine(pen, Width - 1, 0, Width - 1, Height);
            };

            var logoBadge = new Panel { Left = 22, Top = 20, Width = 40, Height = 40, BackColor = Theme.Surface };
            logoBadge.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, logoBadge.Width - 1, logoBadge.Height - 1);
                using (var path = UiPaint.RoundedRect(rect, 10))
                using (var pen = new Pen(Theme.BorderSoft, 1))
                    e.Graphics.DrawPath(pen, path);
            };
            string logoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "attentio_logo.png");
            if (File.Exists(logoPath))
            {
                try
                {
                    var pic = new PictureBox { Left = 8, Top = 8, Width = 24, Height = 24, SizeMode = PictureBoxSizeMode.Zoom, Image = Image.FromFile(logoPath) };
                    logoBadge.Controls.Add(pic);
                }
                catch { /* no logo file next to exe yet */ }
            }

            _btnLog = new NavIconButton(NavIcon.Log) { Left = 19, Top = 84, Width = 46, Height = 46 };
            _btnLog.Click += (s, e) => { var h = LogClicked; if (h != null) h(this, EventArgs.Empty); };
            _btnMonitor = new NavIconButton(NavIcon.Monitor) { Left = 19, Top = 136, Width = 46, Height = 46, Active = true };
            _btnMonitor.Click += (s, e) => { var h = MonitorClicked; if (h != null) h(this, EventArgs.Empty); };

            _btnSettings = new NavIconButton(NavIcon.Settings) { Left = 19, Top = 188, Width = 46, Height = 46 };
            _btnSettings.Click += (s, e) => { var h = SettingsClicked; if (h != null) h(this, EventArgs.Empty); };

            // The mockup's bottom dot is labelled "Virtual display
            // connected", which this app has no driver for. It reports the
            // real Zoom SDK connection instead.
            _dot = new Panel { Left = 38, Top = 0, Width = 9, Height = 9 };
            _dot.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                Color c = _connected ? Theme.Good : Theme.Faint;
                using (var b = new SolidBrush(c))
                    e.Graphics.FillEllipse(b, 0, 0, _dot.Width - 1, _dot.Height - 1);
            };
            Resize += (s, e) => _dot.Top = Height - 28;
            _dot.Top = Height - 28;

            Controls.Add(logoBadge);
            Controls.Add(_btnLog);
            Controls.Add(_btnMonitor);
            Controls.Add(_btnSettings);
            Controls.Add(_dot);

            ApplyLanguage();
        }

        public void SetActive(NavIcon icon)
        {
            _btnLog.Active = icon == NavIcon.Log;
            _btnMonitor.Active = icon == NavIcon.Monitor;
            _btnSettings.Active = icon == NavIcon.Settings;
        }

        /// Every word on this strip is a tooltip, and tooltips are set
        /// once rather than drawn, so a language change has to come back
        /// through here.
        public void ApplyLanguage()
        {
            _tips.SetToolTip(_btnLog, Loc.T("Evaluation log", "Log evaluasi"));
            _tips.SetToolTip(_btnMonitor, Loc.T("Live monitor", "Monitor langsung"));
            _tips.SetToolTip(_btnSettings, Loc.T("Settings", "Pengaturan"));
            SetConnected(_connected);
        }

        public void SetConnected(bool connected)
        {
            _connected = connected;
            _tips.SetToolTip(_dot, connected ? Loc.T("Connected to Zoom", "Terhubung ke Zoom")
                                             : Loc.T("Not connected to Zoom", "Belum terhubung ke Zoom"));
            _dot.Invalidate();
        }
    }

    /// The content area to the right of the sidebar: header (meeting info +
    /// export) + the slide-card grid + a slide-out detail panel.
    /// Which of the mockup's in-meeting screens the dashboard is currently
    /// standing in for.
    internal enum DashboardMode
    {
        /// No class picked at all - nothing to join a meeting *for*.
        NoClass,
        /// Zoom dropped out mid-session - crashed, lost the network, or
        /// the host ended it unexpectedly. The captures so far are on
        /// screen and already saved; the board offers a way back in
        /// rather than throwing the teacher to the log.
        Disconnected,
        /// InMeetingEmpty.dc.html - a class is picked, but no Zoom meeting.
        NoSession,
        /// InMeetingJoined.dc.html - joined, nothing captured yet.
        JoinedWaiting,
        /// InMeeting.dc.html - joined, at least one real capture in.
        Active,
        /// A finished session reopened from the log: same grid, read-only.
        Historical,
    }

    internal sealed class MeetingDashboardPanel : Panel
    {
        public event EventHandler ExportRequested;
        public event EventHandler StartCaptureRequested;
        public event EventHandler LeaveRequested;
        public event EventHandler JoinZoomRequested;
        /// Raised by the header's Rejoin button after a dropped meeting.
        public event EventHandler RejoinRequested;
        /// Raised by the Continue button beside Leave - brings the capture
        /// overlay back without ending the meeting.
        public event EventHandler ContinueRequested;
        /// The board was opened with no class picked - send the teacher to
        /// the evaluation log to make one.
        public event EventHandler CreateClassRequested;

        private readonly Panel _header;
        private readonly FlowLayoutPanel _grid;
        private readonly Panel _eyebrowRow;
        private readonly Label _lblEyebrow;
        private readonly Label _lblUpdated;
        private readonly Label _lblTitle;
        private readonly Label _lblSubline;
        private readonly RoundedButton _btnExport;
        private readonly RoundedButton _btnStartCapture;
        private readonly RoundedButton _btnLeave;
        private readonly RoundedButton _btnRejoin;
        private readonly RoundedButton _btnContinue;
        private readonly Panel _connectedPill;
        private readonly WigglingMascot _picPeek;
        private readonly Panel _emptyBoard;
        private readonly Panel _waitingBoard;
        private readonly Panel _noClassBoard;
        private readonly BoardParts _emptyParts;
        private readonly BoardParts _waitingParts;
        private readonly BoardParts _noClassParts;
        private float _scale = 1f;

        /// The pieces of a centered "nothing here yet" board, kept so the
        /// whole thing can be rescaled when the window grows.
        private sealed class BoardParts
        {
            public Panel Root;
            public Panel Center;
            public WigglingMascot Mascot;
            public RoundedButton Button;
            public Label Caption;
            public int DesignWidth;
            public int DesignHeight;
            public int DesignMascotWidth;
            public int DesignMascotHeight;
        }
        private Panel _detailPanel;
        private System.Windows.Forms.Timer _slideTimer;
        private DateTime _lastUpdate = DateTime.Now;
        private DashboardMode _mode = DashboardMode.NoSession;
        private SessionRecord _loadedSession;

        /// The saved session currently replayed on the board, if any - so
        /// the teacher can pick it back up rather than only look at it.
        public SessionRecord LoadedSession { get { return _loadedSession; } }

        private static Image LoadImage(string fileName)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", fileName);
            if (!File.Exists(path)) return null;
            try { return Image.FromFile(path); } catch { return null; }
        }

        private static Image LoadMascot()
        {
            return LoadImage("attentio_mascot.png");
        }

        /// The wider "peeking" sprite that stands behind the status pill.
        /// Falls back to the plain mascot if it isn't deployed yet.
        private static Image LoadPeek()
        {
            return LoadImage("attentio_peek.png") ?? LoadMascot();
        }

        /// The sprite for the empty board - the mascot with its gear,
        /// waiting to be let into a meeting.
        private static Image LoadEmptyMascot()
        {
            return LoadImage("attentio_empty.png") ?? LoadMascot();
        }

        /// The mascot with its pencil, for "you haven't made a class yet".
        private static Image LoadClassMascot()
        {
            return LoadImage("attentio_class.png") ?? LoadMascot();
        }

        public DashboardMode Mode { get { return _mode; } }

        public MeetingDashboardPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = Theme.Surface;

            _header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Surface };
            _header.Paint += (s, e) =>
            {
                using (var pen = new Pen(Theme.Divider))
                    e.Graphics.DrawLine(pen, 0, _header.Height - 1, _header.Width, _header.Height - 1);
            };

            _lblTitle = new Label
            {
                Left = 28, Top = 15, Width = 460, Height = 22,
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = Theme.Ink,
                AutoEllipsis = true,
            };
            _lblSubline = new Label
            {
                Left = 28, Top = 37, Width = 460, Height = 18,
                Font = new Font("Segoe UI", 8f),
                ForeColor = Theme.Muted,
                AutoEllipsis = true,
            };

            // Shown only while genuinely joined to a meeting, so unlike the
            // mockup's "Virtual display connected" badge this one is always
            // telling the truth.
            _connectedPill = new Panel { Width = 150, Height = 24, Top = 19, Visible = false };
            _connectedPill.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                int h = _connectedPill.Height;
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, _connectedPill.Width - 1, h - 1), 999))
                {
                    using (var bg = new SolidBrush(Theme.TintBg(Color.FromArgb(0xEC, 0xFD, 0xF5), Theme.Good))) g.FillPath(bg, path);
                    using (var pen = new Pen(Theme.TintBorder(Color.FromArgb(0xA7, 0xF3, 0xD0), Theme.Good))) g.DrawPath(pen, path);
                }
                int dot = PillDotSize(h);
                int dx = PillDotLeft(h);
                using (var brush = new SolidBrush(Theme.Good))
                    g.FillEllipse(brush, dx, (h - dot) / 2, dot, dot);
                // Font follows the pill's height - a fixed 8pt left the
                // capsule stretched around tiny text once scaled up.
                int textLeft = dx + dot + PillTextGap(h);
                using (var font = new Font("Segoe UI", PillFontSize(h), FontStyle.Bold))
                    TextRenderer.DrawText(g, ConnectedText, font,
                        new Rectangle(textLeft, 0, _connectedPill.Width - textLeft - PillRightPad(h), h),
                        Theme.TintInk(Color.FromArgb(0x04, 0x78, 0x57), Theme.Good),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            };

            // The mascot peeking out of the header on InMeetingJoined.dc.html.
            // Stopped (never Start()ed), so it's a crisp still rather than a
            // second thing wiggling on screen.
            _picPeek = new WigglingMascot
            {
                Width = 92, Height = 64, Top = 8, Visible = false,
                Image = LoadPeek(),
                FitFactor = 1f,
                AlignBottom = true,
            };

            _btnLeave = new RoundedButton
            {
                Text = Loc.T("Leave", "Keluar"),
                Width = 84, Height = 32, Top = 16,
                CornerRadius = 8,
                DesignBackColor = Theme.Surface,
                BorderColor = Theme.TintBorder(Color.FromArgb(0xFC, 0xA5, 0xA5), Theme.Danger),
                BorderThickness = 1,
                HoverBackColor = Theme.TintBg(Color.FromArgb(0xFE, 0xF2, 0xF2), Theme.Danger),
                ForeColor = Theme.TintInk(Color.FromArgb(0xB9, 0x1C, 0x1C), Theme.Danger),
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            };
            _btnLeave.Click += (s, e) => { var h = LeaveRequested; if (h != null) h(this, EventArgs.Empty); };

            _btnExport = new RoundedButton
            {
                Text = Loc.T("Export report", "Ekspor laporan"),
                Width = 130, Height = 32, Top = 16,
                CornerRadius = 8,
                DesignBackColor = Theme.Surface,
                BorderColor = Theme.Border,
                BorderThickness = 1,
                HoverBackColor = Theme.Hover,
                ForeColor = Theme.InkSoft,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            };
            _btnExport.Click += (s, e) => { var h = ExportRequested; if (h != null) h(this, EventArgs.Empty); };

            _btnStartCapture = new RoundedButton
            {
                Text = Loc.T("Start Capture", "Mulai Tangkap"),
                Width = 142, Height = 32, Top = 16,
                CornerRadius = 8,
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            };
            _btnStartCapture.Click += (s, e) => { var h = StartCaptureRequested; if (h != null) h(this, EventArgs.Empty); };

            // Shown only after the meeting drops. Sits beside Export so the
            // two things you can do with a half-finished session - take the
            // report, or go back in for more - are next to each other.
            _btnRejoin = new RoundedButton
            {
                Width = 132, Height = 32, Top = 16,
                CornerRadius = 8,
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
                Visible = false,
            };
            _btnRejoin.Click += (s, e) => { var h = RejoinRequested; if (h != null) h(this, EventArgs.Empty); };

            // Floats next to Leave while in a meeting: the way back to the
            // capture widget after the teacher has stopped it to look at
            // the board. Without it the only route back is the header's
            // Start Capture, which is hidden until the first capture lands.
            _btnContinue = new RoundedButton
            {
                // Set here as well as in ApplyLanguage: that only runs on a
                // language change, so without this the button came up blank.
                Text = Loc.T("Continue", "Lanjutkan"),
                Width = 96, Height = 32,
                CornerRadius = 8,
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
                Visible = false,
            };
            _btnContinue.Click += (s, e) => { var h = ContinueRequested; if (h != null) h(this, EventArgs.Empty); };

            _header.Resize += (s, e) => PositionHeaderItems();

            _header.Controls.Add(_lblTitle);
            _header.Controls.Add(_lblSubline);
            _header.Controls.Add(_picPeek);
            _header.Controls.Add(_btnRejoin);
            _header.Controls.Add(_connectedPill);
            _header.Controls.Add(_btnExport);
            _header.Controls.Add(_btnStartCapture);

            var body = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Padding = new Padding(28, 16, 28, 16) };

            _eyebrowRow = new Panel { Dock = DockStyle.Top, Height = 28, BackColor = Theme.Surface };
            _lblEyebrow = new Label
            {
                Left = 0, Top = 0, Width = 420, Height = 20,
                Font = new Font("Segoe UI", 8f, FontStyle.Bold),
                ForeColor = Theme.MutedStrong,
            };
            _lblUpdated = new Label
            {
                Top = 0, Width = 220, Height = 20,
                TextAlign = ContentAlignment.TopRight,
                Font = new Font("Segoe UI", 8f),
                ForeColor = Theme.Muted,
            };
            _eyebrowRow.Resize += (s, e) =>
                _lblUpdated.Left = Math.Max(0, _eyebrowRow.Width - _lblUpdated.Width);
            _eyebrowRow.Controls.Add(_lblEyebrow);
            _eyebrowRow.Controls.Add(_lblUpdated);

            _grid = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = Theme.Surface,
            };
            // Cards are sized to the column count rather than a fixed
            // width, so they wrap into rows of four and the grid scrolls
            // once there are more than fit - no "+N more" tile.
            _grid.Resize += (s, e) => LayoutGrid();

            // InMeetingEmpty.dc.html - a named session with no Zoom meeting
            // behind it yet.
            _emptyParts = BuildCenteredBoard(
                Loc.T("Join Zoom", "Gabung Zoom"),
                Loc.T("wew! its still empty, let Attentio join Zoom and start helping you evaluate!",
                      "wah! masih kosong, ajak Attentio gabung ke Zoom dan mulai bantu Anda mengevaluasi!"),
                LoadEmptyMascot(),
                (s, e) => { var h = JoinZoomRequested; if (h != null) h(this, EventArgs.Empty); });
            _emptyBoard = _emptyParts.Root;

            // Nothing picked at all - there's no point offering to join a
            // meeting, so send them off to make a class first.
            _noClassParts = BuildCenteredBoard(
                Loc.T("Create Class", "Buat Kelas"),
                Loc.T("Before Attentio can join and start evaluating, it needs a class to put the results under.",
                      "Sebelum Attentio bisa gabung dan mulai mengevaluasi, hasilnya perlu kelas untuk ditaruh."),
                LoadClassMascot(),
                (s, e) => { var h = CreateClassRequested; if (h != null) h(this, EventArgs.Empty); });
            _noClassBoard = _noClassParts.Root;

            // InMeetingJoined.dc.html - in the room, waiting on the first read.
            _waitingParts = BuildCenteredBoard(
                Loc.T("Start Capture", "Mulai Tangkap"),
                Loc.T("Attentio's in the room! Press Capture whenever you're ready for the first read.",
                      "Attentio sudah di dalam! Tekan Tangkap kapan pun Anda siap untuk bacaan pertama."),
                null,
                (s, e) => { var h = StartCaptureRequested; if (h != null) h(this, EventArgs.Empty); });
            _waitingBoard = _waitingParts.Root;

            body.Controls.Add(_grid);
            body.Controls.Add(_emptyBoard);
            body.Controls.Add(_noClassBoard);
            body.Controls.Add(_waitingBoard);
            body.Controls.Add(_eyebrowRow);

            Controls.Add(body);
            Controls.Add(_header);

            // Leave floats in the bottom-right corner of the board rather
            // than in the header - it's a deliberate, occasional action and
            // the design keeps the header for status, not controls.
            Controls.Add(_btnLeave);
            Controls.Add(_btnContinue);
            _btnLeave.BringToFront();
            _btnContinue.BringToFront();

            Resize += (s, e) =>
            {
                UpdateScale();
                PositionFloatingLeave();
                if (_detailPanel != null && _slideTimer == null)
                {
                    _detailPanel.Height = Height;
                    _detailPanel.Left = Math.Max(0, Width - _detailPanel.Width);
                }
            };
            // A hidden Dock=Fill panel is skipped by the layout engine, so
            // until this becomes visible the header is still sized 200px
            // wide and everything in it gets positioned off to the left.
            // Re-run the layout the moment it's actually on screen.
            VisibleChanged += (s, e) =>
            {
                if (!Visible) return;
                UpdateScale();
                PositionHeaderItems();
            };

            SetHeader(Loc.T("No session", "Belum ada sesi"),
                      Loc.T("Pick or add one in the evaluation log", "Pilih atau tambahkan di log evaluasi"));
            ApplyMode();
            UpdateEyebrow();
        }

        /// The dashboard is drawn at the mockup's scale (a 1040x660 window
        /// less the 72px sidebar). Maximised, that leaves everything looking
        /// marooned, so grow with the window - capped, like the join screen.
        private void UpdateScale()
        {
            if (Width <= 0 || Height <= 0) return;
            // Measured in design units - see the note in
            // MainForm.LayoutJoinScreen about why raw pixels won't do.
            float dpi = Dpi.Scale(this);
            float fit = Math.Min(Width / (968f * dpi), Height / (616f * dpi));
            float grow = Math.Max(1f, Math.Min(1f + (fit - 1f) * 0.4f, 1.22f));
            float next = grow * dpi;
            if (Math.Abs(next - _scale) < 0.01f) return;
            _scale = next;
            ApplyScale();
        }

        private void ApplyScale()
        {
            float s = _scale;
            bool live = _mode == DashboardMode.JoinedWaiting || _mode == DashboardMode.Active;

            _header.Height = Px(live ? 84 : 64, s);
            _lblTitle.Font = new Font("Segoe UI", 10.5f * s, FontStyle.Bold);
            _lblSubline.Font = new Font("Segoe UI", 8f * s);
            _lblEyebrow.Font = new Font("Segoe UI", 8f * s, FontStyle.Bold);
            _lblEyebrow.Height = Px(20, s);
            _lblEyebrow.Width = Px(560, s);
            _lblUpdated.Font = new Font("Segoe UI", 8f * s);
            _lblUpdated.Height = Px(20, s);
            _lblUpdated.Width = Px(220, s);
            _eyebrowRow.Height = Px(30, s);
            LayoutGrid();

            _btnExport.Size = new Size(Px(130, s), Px(32, s));
            _btnExport.Font = new Font("Segoe UI", 8.75f * s, FontStyle.Bold);
            _btnStartCapture.Size = new Size(Px(142, s), Px(32, s));
            _btnStartCapture.Font = new Font("Segoe UI", 8.75f * s, FontStyle.Bold);
            _btnLeave.Size = new Size(Px(96, s), Px(32, s));
            _btnLeave.Font = new Font("Segoe UI", 8.75f * s, FontStyle.Bold);
            _btnContinue.Size = new Size(Px(96, s), Px(32, s));
            _btnContinue.Font = new Font("Segoe UI", 8.75f * s, FontStyle.Bold);
            _btnRejoin.Size = new Size(Px(132, s), Px(32, s));
            _btnRejoin.Font = new Font("Segoe UI", 8.75f * s, FontStyle.Bold);
            _connectedPill.Height = Px(24, s);
            SizeConnectedPill();
            // Sized against the slimmer capsule, so it peeks just over the
            // top rather than looming above it.
            _picPeek.Size = new Size(Px(54, s), Px(37, s));

            ScaleBoard(_emptyParts, s);
            ScaleBoard(_waitingParts, s);
            ScaleBoard(_noClassParts, s);
            PositionHeaderItems();
        }

        private static int Px(float design, float scale)
        {
            return (int)Math.Round(design * scale);
        }

        private static string ConnectedText
        {
            get { return Loc.T("Connected to Zoom", "Terhubung ke Zoom"); }
        }

        // Deliberately compact - this is a quiet status marker, not a
        // headline, so it stays small even as the rest of the board grows.
        private static int PillDotSize(int height) { return Math.Max(5, height / 5); }
        private static int PillDotLeft(int height) { return Math.Max(7, height / 3); }
        private static int PillTextGap(int height) { return Math.Max(4, height / 6); }
        private static int PillRightPad(int height) { return Math.Max(8, height / 2); }
        private static float PillFontSize(int height) { return Math.Max(7f, height * 0.30f); }

        /// Retexts what a language change cannot reach on its own. The
        /// sublines, the eyebrow and the card stamps all rebuild on their
        /// own timers, and the detail panel is rebuilt each time it opens,
        /// so none of those need listing here.
        public void ApplyLanguage()
        {
            _btnLeave.Text = Loc.T("Leave", "Keluar");
            _btnRejoin.Text = RejoinText();
            _btnContinue.Text = Loc.T("Continue", "Lanjutkan");
            _btnExport.Text = Loc.T("Export report", "Ekspor laporan");
            _btnStartCapture.Text = Loc.T("Start Capture", "Mulai Tangkap");

            RetextBoard(_emptyParts, Loc.T("Join Zoom", "Gabung Zoom"),
                Loc.T("wew! its still empty, let Attentio join Zoom and start helping you evaluate!",
                      "wah! masih kosong, ajak Attentio gabung ke Zoom dan mulai bantu Anda mengevaluasi!"));
            RetextBoard(_noClassParts, Loc.T("Create Class", "Buat Kelas"),
                Loc.T("Before Attentio can join and start evaluating, it needs a class to put the results under.",
                      "Sebelum Attentio bisa gabung dan mulai mengevaluasi, hasilnya perlu kelas untuk ditaruh."));
            RetextBoard(_waitingParts, Loc.T("Start Capture", "Mulai Tangkap"),
                Loc.T("Attentio's in the room! Press Capture whenever you're ready for the first read.",
                      "Attentio sudah di dalam! Tekan Tangkap kapan pun Anda siap untuk bacaan pertama."));

            // The capsule is sized to its own text, which just changed.
            SizeConnectedPill();
            PositionHeaderItems();
            Invalidate(true);
        }

        private static void RetextBoard(BoardParts board, string button, string caption)
        {
            if (board == null) return;
            if (board.Button != null) board.Button.Text = button;
            if (board.Caption != null) board.Caption.Text = caption;
        }

        /// Width follows the label so the capsule hugs its text.
        private void SizeConnectedPill()
        {
            int h = _connectedPill.Height;
            int dot = PillDotSize(h);
            int dx = PillDotLeft(h);
            using (var g = CreateGraphics())
            using (var font = new Font("Segoe UI", PillFontSize(h), FontStyle.Bold))
            {
                int text = TextRenderer.MeasureText(g, ConnectedText, font).Width;
                _connectedPill.Width = dx + dot + PillTextGap(h) + text + PillRightPad(h);
            }
        }

        private void ScaleBoard(BoardParts board, float s)
        {
            if (board == null) return;
            int cw = Px(board.DesignWidth, s);
            int ch = Px(board.DesignHeight, s);
            board.Center.Size = new Size(cw, ch);

            int y = 0;
            if (board.Mascot != null)
            {
                int mw = Px(board.DesignMascotWidth, s);
                int mh = Px(board.DesignMascotHeight, s);
                board.Mascot.Size = new Size(mw, mh);
                board.Mascot.Left = (cw - mw) / 2;
                board.Mascot.Top = 0;
                y = Px(board.DesignMascotHeight + 12, s);
            }

            int bw = Px(200, s), bh = Px(44, s);
            board.Button.Size = new Size(bw, bh);
            board.Button.Left = (cw - bw) / 2;
            board.Button.Top = y;
            board.Button.Font = new Font("Segoe UI", 10f * s, FontStyle.Bold);

            board.Caption.Bounds = new Rectangle(Px(10, s), y + Px(56, s), cw - Px(20, s), Px(48, s));
            board.Caption.Font = new Font("Segoe UI", 8.25f * s);

            board.Center.Left = Math.Max(0, (board.Root.Width - cw) / 2);
            board.Center.Top = Math.Max(0, (board.Root.Height - ch) / 2);
        }

        /// The centered call-to-action both "nothing here yet" screens use:
        /// optional mascot, one primary button, one line of copy.
        private BoardParts BuildCenteredBoard(string buttonText, string caption, Image sprite, EventHandler onClick)
        {
            const int boardWidth = 340;
            // Box sized from the sprite's own aspect ratio - these mascots
            // are all wider than they are tall, and a square box would
            // letterbox them.
            const int mascotH = 111;
            bool withMascot = sprite != null;
            int mascotW = withMascot
                ? (int)Math.Round(mascotH * (sprite.Width / (double)sprite.Height))
                : 0;

            int y = withMascot ? mascotH + 12 : 0;

            var board = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Visible = false };
            var center = new Panel { Width = boardWidth, Height = y + 112 };

            WigglingMascot mascot = null;
            if (withMascot)
            {
                mascot = new WigglingMascot
                {
                    Left = (boardWidth - mascotW) / 2, Top = 0,
                    Width = mascotW, Height = mascotH,
                    Image = sprite,
                    FitFactor = 1f,
                };
                center.Controls.Add(mascot);
            }

            var button = new RoundedButton
            {
                Text = buttonText,
                Left = 70, Top = y, Width = 200, Height = 44,
                CornerRadius = 10,
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
            };
            button.Click += onClick;

            var lbl = new Label
            {
                Text = caption,
                Left = 10, Top = y + 56, Width = 320, Height = 48,
                TextAlign = ContentAlignment.TopCenter,
                Font = new Font("Segoe UI", 8.25f),
                ForeColor = Theme.Muted,
            };

            center.Controls.Add(button);
            center.Controls.Add(lbl);
            board.Controls.Add(center);

            EventHandler recenter = (s, e) =>
            {
                center.Left = Math.Max(0, (board.Width - center.Width) / 2);
                center.Top = Math.Max(0, (board.Height - center.Height) / 2);
            };
            board.Resize += recenter;
            recenter(board, EventArgs.Empty);

            return new BoardParts
            {
                Root = board,
                Center = center,
                Mascot = mascot,
                Button = button,
                Caption = lbl,
                DesignWidth = boardWidth,
                DesignHeight = y + 112,
                DesignMascotWidth = mascotW,
                DesignMascotHeight = mascotH,
            };
        }

        /// Header layout, matching InMeetingJoined.dc.html: session title on
        /// the left, the connection pill pinned top-right with the mascot
        /// peeking out from behind it. Leave sits on a second row directly
        /// under the pill - the design has no Leave control at all, but the
        /// app needs one, and under the pill is where it was asked for.
        private void PositionHeaderItems()
        {
            if (_header.Width <= 0) return;
            float s = _scale;
            int pad = Px(24, s);
            int gap = Px(10, s);
            int row1 = Px(16, s);

            int right = _header.Width - pad;

            if (_btnStartCapture.Visible)
            {
                _btnStartCapture.Top = row1;
                _btnStartCapture.Left = right - _btnStartCapture.Width;
                right = _btnStartCapture.Left - gap;
            }
            if (_btnExport.Visible)
            {
                _btnExport.Top = row1;
                _btnExport.Left = right - _btnExport.Width;
                right = _btnExport.Left - gap;
            }
            if (_btnRejoin.Visible)
            {
                _btnRejoin.Top = row1;
                _btnRejoin.Left = right - _btnRejoin.Width;
                right = _btnRejoin.Left - gap;
            }
            // The title block is centred in the header, and the pill is
            // centred on the title block, so the two line up across the
            // header instead of the pill floating low.
            int titleH = Px(24, s);
            int sublineH = Px(20, s);
            int blockH = titleH + sublineH;
            int blockTop = Math.Max(Px(8, s), (_header.Height - blockH) / 2);

            _lblTitle.Left = pad + Px(4, s);
            _lblTitle.Top = blockTop;
            _lblTitle.Height = titleH;
            _lblSubline.Left = _lblTitle.Left;
            _lblSubline.Top = blockTop + titleH;
            _lblSubline.Height = sublineH;

            if (_connectedPill.Visible)
            {
                _connectedPill.Top = blockTop + (blockH - _connectedPill.Height) / 2;
                _connectedPill.Left = _header.Width - pad - _connectedPill.Width;
                right = Math.Min(right, _connectedPill.Left - gap);
            }
            if (_picPeek.Visible)
            {
                // Standing behind the pill with only its feet tucked out of
                // sight - the capsule overlaps the bottom few pixels, the
                // whole body shows above it.
                int cx = _connectedPill.Visible
                    ? _connectedPill.Left + (_connectedPill.Width - _picPeek.Width) / 2
                    : _header.Width - pad - _picPeek.Width;
                int bottom = _connectedPill.Visible
                    ? _connectedPill.Top + Px(8, s)
                    : _header.Height - 1;
                _picPeek.Left = Math.Max(0, cx);
                _picPeek.Top = Math.Max(0, bottom - _picPeek.Height);
                _picPeek.SendToBack();
            }

            int textRoom = Math.Max(Px(160, s), right - _lblTitle.Left - gap);
            _lblTitle.Width = textRoom;
            _lblSubline.Width = textRoom;

            PositionFloatingLeave();
        }

        /// "Rejoin" reads wrong on a class from last week, and "Continue"
        /// reads wrong thirty seconds after Zoom fell over.
        private string RejoinText()
        {
            return _mode == DashboardMode.Historical
                ? Loc.T("Continue class", "Lanjutkan kelas")
                : Loc.T("Rejoin Zoom", "Gabung Ulang");
        }

        private void PositionFloatingLeave()
        {
            if (_btnLeave == null || !_btnLeave.Visible) return;
            int margin = Px(24, _scale);
            _btnLeave.Left = Math.Max(0, Width - margin - _btnLeave.Width);
            _btnLeave.Top = Math.Max(0, Height - margin - _btnLeave.Height);
            _btnLeave.BringToFront();

            if (_btnContinue == null || !_btnContinue.Visible) return;
            _btnContinue.Top = _btnLeave.Top;
            _btnContinue.Left = Math.Max(0, _btnLeave.Left - Px(10, _scale) - _btnContinue.Width);
            _btnContinue.BringToFront();
        }

        public void SetHeader(string title, string subline)
        {
            _lblTitle.Text = title ?? "";
            _lblSubline.Text = subline ?? "";
        }

        public void SetMode(DashboardMode mode)
        {
            _mode = mode;
            ApplyMode();
        }

        private void ApplyMode()
        {
            bool hasSlides = SlideCount > 0;
            bool live = _mode == DashboardMode.JoinedWaiting || _mode == DashboardMode.Active;
            bool showGrid = (_mode == DashboardMode.Active
                          || _mode == DashboardMode.Historical
                          || _mode == DashboardMode.Disconnected) && hasSlides;

            _emptyBoard.Visible = _mode == DashboardMode.NoSession;
            _noClassBoard.Visible = _mode == DashboardMode.NoClass;
            _waitingBoard.Visible = _mode == DashboardMode.JoinedWaiting && !hasSlides;
            _grid.Visible = showGrid;
            _eyebrowRow.Visible = showGrid;

            _btnExport.Visible = showGrid;
            // No header Start Capture while waiting - the centered board is
            // already offering exactly that button, as in the mockup.
            _btnStartCapture.Visible = _mode == DashboardMode.Active;
            // Shown after a drop, and on a replayed session - a crash that
            // took the whole app down leaves the class sitting in the log,
            // and reopening it there is how the teacher comes back to it.
            _btnRejoin.Visible = _mode == DashboardMode.Disconnected
                              || (_mode == DashboardMode.Historical && hasSlides);
            _btnRejoin.Text = RejoinText();
            _btnLeave.Visible = live;
            _btnContinue.Visible = live;
            _connectedPill.Visible = _mode == DashboardMode.JoinedWaiting;
            _picPeek.Visible = _mode == DashboardMode.JoinedWaiting;

            // Slightly taller while live, purely so the mascot has room to
            // stand behind the status pill.
            _header.Height = Px(live ? 84 : 64, _scale);

            PositionHeaderItems();
        }

        /// Replays a saved session onto the grid, read-only: no capture, no
        /// leave, no live timer - just its real stored captures.
        public void LoadHistorical(SessionRecord session)
        {
            ClearSlides();

            // Set the mode BEFORE the cards go in: each card reads it to
            // decide between a relative stamp and a clock time, and a
            // session from last week must not say "12s ago".
            _mode = DashboardMode.Historical;

            if (session.Slides != null)
            {
                foreach (var snapshot in session.Slides)
                {
                    AddSlideCard(new SlideRecord
                    {
                        Id = snapshot.Id,
                        CapturedAt = snapshot.CapturedAt,
                        Counts = snapshot.Counts ?? new Dictionary<string, int>(),
                        SegmentId = snapshot.SegmentId,
                        Students = snapshot.Students ?? new List<StudentObservation>(),
                    });
                }
            }
            SetHeader(session.Title(),
                Loc.T("Saved ", "Tersimpan ") + session.StartedAt.ToString("MMM d, yyyy HH:mm") +
                "  \u00b7  " + session.Duration().ToString(@"hh\:mm\:ss") +
                "  \u00b7  " + session.StudentCount() + Loc.T(" students", " mahasiswa"));
            _loadedSession = session;
            SetMode(DashboardMode.Historical);
            UpdateEyebrow();
        }

        /// Live meeting header: the session title stays put on the top line,
        /// the subline tracks the real meeting ID and elapsed time.
        public void SetMeetingInfo(string meetingId, TimeSpan elapsed)
        {
            string id = string.IsNullOrEmpty(meetingId) ? "-" : meetingId;
            string clock = elapsed.ToString(@"hh\:mm\:ss");
            _lblSubline.Text = _mode == DashboardMode.JoinedWaiting
                ? Loc.T("Joined  \u00b7  Meeting ", "Tergabung  \u00b7  Rapat ") + id + "  \u00b7  " + clock + Loc.T(" elapsed", " berjalan")
                : Loc.T("Meeting ", "Rapat ") + id + "  \u00b7  " + clock + Loc.T(" elapsed", " berjalan");
        }

        public int SlideCount => _grid.Controls.Count;

        /// Every capture behind the cards, across all slides.
        public int TakeCount => Slides.Sum(s => s.Takes == null ? 1 : s.Takes.Count);

        public IEnumerable<SlideRecord> Slides => _grid.Controls.OfType<SlideCard>().Select(c => c.Record);

        private const int GridColumns = 4;

        /// Sizes every card so exactly GridColumns fit across the grid,
        /// letting the rest wrap onto following rows.
        private void LayoutGrid()
        {
            if (_grid == null || _grid.Controls.Count == 0) return;

            int available = _grid.ClientSize.Width;
            if (available <= 0) return;

            int margin = Px(6, _scale);
            int cardW = (available - GridColumns * margin * 2 - Px(4, _scale)) / GridColumns;
            if (cardW < Px(140, _scale)) cardW = Px(140, _scale);
            int cardH = Px(92, _scale);

            _grid.SuspendLayout();
            foreach (SlideCard card in _grid.Controls.OfType<SlideCard>())
            {
                card.UiScale = _scale;
                card.Margin = new Padding(margin);
                card.Size = new Size(cardW, cardH);
            }
            _grid.ResumeLayout();
        }

        /// Files a capture under its slide. Every capture taken inside one
        /// play-to-pause segment is a take of the same slide, so they share
        /// one card; a one-off manual capture (segment 0) is a slide of its
        /// own.
        private void AddSlideCard(SlideRecord take)
        {
            if (take.SegmentId > 0)
            {
                var existing = _grid.Controls.OfType<SlideCard>()
                    .FirstOrDefault(c => c.Record.SegmentId == take.SegmentId);
                if (existing != null)
                {
                    existing.Record.Takes.Add(take);
                    existing.Record.Aggregate();
                    existing.Invalidate();
                    // An open panel on this slide is showing stale takes.
                    if (_detailRecord == existing.Record) ShowDetail(existing.Record, _detailOverall);
                    return;
                }
            }

            var record = new SlideRecord
            {
                Id = _grid.Controls.Count + 1,
                SegmentId = take.SegmentId,
                Takes = new List<SlideRecord> { take },
            };
            record.Aggregate();

            var card = new SlideCard(record)
            {
                UiScale = _scale,
                // A replayed session shows real clock times; a live one
                // counts up from each capture.
                RelativeTime = _mode != DashboardMode.Historical,
            };
            card.Picked += (s, e) => ShowDetail(record, false);
            _grid.Controls.Add(card);
            LayoutGrid();
        }

        public void AddSlide(SlideRecord record)
        {
            AddSlideCard(record);
            _lastUpdate = DateTime.Now;
            // The first real capture is what turns the "waiting" screen into
            // the grid - InMeetingJoined.dc.html becoming InMeeting.dc.html.
            if (_mode == DashboardMode.JoinedWaiting) _mode = DashboardMode.Active;
            ApplyMode();
            UpdateEyebrow();
        }

        public void ClearSlides()
        {
            foreach (Control c in _grid.Controls.Cast<Control>().ToList()) c.Dispose();
            _grid.Controls.Clear();
            CloseDetail();
            ApplyMode();
            UpdateEyebrow();
        }

        public void RefreshUpdatedLabel() => UpdateEyebrow();

        private void UpdateEyebrow()
        {
            int secs = Math.Max(0, (int)(DateTime.Now - _lastUpdate).TotalSeconds);
            string ago = secs < 2 ? Loc.T("just now", "baru saja") : secs + Loc.T("s ago", " dtk lalu");
            // No invented "18 of 24 captured" denominator - the app has no
            // roster, so it reports only what it actually has.
            string counts = Loc.T("EVALUATION  \u00b7  ", "EVALUASI  \u00b7  ") + SlideCount
                            + Loc.T(" SLIDE(S)  \u00b7  ", " SLIDE  \u00b7  ") + TakeCount + Loc.T(" TAKE(S)", " PENGAMBILAN");
            _lblEyebrow.Text = _mode == DashboardMode.Historical ? counts + Loc.T(" SAVED", " TERSIMPAN") : counts;
            _lblUpdated.Text = _mode == DashboardMode.Historical ? "" : Loc.T("Updated ", "Diperbarui ") + ago;

            // Relative "12s ago" stamps on the cards go stale otherwise.
            if (_mode != DashboardMode.Historical)
            {
                foreach (SlideCard card in _grid.Controls.OfType<SlideCard>()) card.Invalidate();
            }
        }

        /// The slide whose panel is open, and which of its two views is up.
        private SlideRecord _detailRecord;
        private bool _detailOverall;

        /// Opens (or re-renders) the panel for one slide. It opens on the
        /// per-student view - every student, what each take labelled them -
        /// with the old class-level donut one button away at the top.
        private void ShowDetail(SlideRecord record, bool overall)
        {
            bool alreadyOpen = _detailPanel != null;
            DisposeDetailPanel();
            SetCardsDimmed(true);
            _detailRecord = record;
            _detailOverall = overall;

            var takes = record.Takes ?? new List<SlideRecord> { record };
            int pad = Px(22, _scale);

            // The student table grows a column per take; give it room, but
            // never cover more than ~2/3 of the board.
            int nameCol = Px(150, _scale);
            int takeCol = Px(84, _scale);
            int wanted = pad * 2 + nameCol + takes.Count * takeCol + Px(10, _scale);
            int panelW = Math.Max(Px(360, _scale), Math.Min(wanted, (int)(Width * 0.66)));
            if (overall) panelW = Px(340, _scale);
            int inner = panelW - pad * 2;

            _detailPanel = new Panel
            {
                Width = panelW,
                Height = Height,
                Top = 0,
                Left = alreadyOpen ? Math.Max(0, Width - panelW) : Width,
                BackColor = Theme.Surface,
            };
            _detailPanel.Paint += (s, e) =>
            {
                using (var pen = new Pen(Theme.BorderSoft))
                    e.Graphics.DrawLine(pen, 0, 0, 0, _detailPanel.Height);
            };

            var lblHeader = new Label
            {
                Text = "Slide " + record.Id.ToString("00"),
                Left = pad, Top = Px(22, _scale), Width = inner - Px(34, _scale), Height = Px(24, _scale),
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = Theme.Ink,
            };
            var btnClose = new RoundedButton
            {
                Text = "\u2715",
                Left = pad + inner - Px(26, _scale), Top = Px(21, _scale),
                Width = Px(26, _scale), Height = Px(26, _scale),
                CornerRadius = Px(8, _scale),
                DesignBackColor = Color.Transparent,
                HoverBackColor = Theme.HoverStrong,
                ForeColor = Theme.MutedStrong,
                Font = new Font("Segoe UI", 9f),
            };
            btnClose.Click += (s, e) => CloseDetail();

            DateTime first = takes.Min(t => t.CapturedAt);
            DateTime last = takes.Max(t => t.CapturedAt);
            string when = first == last
                ? first.ToString("HH:mm:ss")
                : first.ToString("HH:mm") + " \u2013 " + last.ToString("HH:mm");
            var lblTime = new Label
            {
                Text = takes.Count + Loc.T(takes.Count == 1 ? " take" : " takes", " pengambilan")
                       + "  \u00b7  " + when,
                Left = pad, Top = Px(48, _scale), Width = inner, Height = Px(18, _scale),
                Font = new Font("Segoe UI", 7.75f),
                ForeColor = Theme.Muted,
            };

            // The view switch sits at the top, under the title: the class
            // summary is a button press away from the student list.
            var btnToggle = new RoundedButton
            {
                Text = overall
                    ? "\u2190  " + Loc.T("Per-student results", "Hasil per mahasiswa")
                    : Loc.T("Overall evaluation", "Evaluasi keseluruhan") + "  \u2192",
                Left = pad, Top = Px(74, _scale), Width = inner, Height = Px(36, _scale),
                CornerRadius = Px(10, _scale),
                DesignBackColor = overall ? Theme.Surface : Theme.Brand,
                HoverBackColor = overall ? Theme.Hover : Theme.BrandHover,
                BorderColor = overall ? Theme.BorderSoft : Color.Transparent,
                BorderThickness = overall ? 1 : 0,
                ForeColor = overall ? Theme.InkSoft : Color.White,
                Font = new Font("Segoe UI", 9f, FontStyle.Bold),
            };
            // Rebuilding disposes this very button, so do it after its
            // click has finished unwinding.
            btnToggle.Click += (s, e) => BeginInvoke((Action)(() => ShowDetail(record, !overall)));

            _detailPanel.Controls.Add(lblHeader);
            _detailPanel.Controls.Add(btnClose);
            _detailPanel.Controls.Add(lblTime);
            _detailPanel.Controls.Add(btnToggle);

            int bodyTop = btnToggle.Bottom + Px(16, _scale);
            var body = new Panel
            {
                Left = pad, Top = bodyTop, Width = inner,
                Height = Math.Max(Px(120, _scale), Height - bodyTop - Px(12, _scale)),
                BackColor = Theme.Surface,
            };
            _detailPanel.Controls.Add(body);

            if (overall) BuildOverallView(body, record);
            else BuildStudentsView(body, takes, nameCol, takeCol);

            Controls.Add(_detailPanel);
            _detailPanel.BringToFront();
            if (alreadyOpen) _detailPanel.Left = Math.Max(0, Width - panelW);
            else StartDetailSlide(panelW);
        }

        /// One cell of the student table: what one take said about one
        /// student.
        private struct TakeCell
        {
            public string Key;    // palette key, drives the chip colour
            public string Text;   // what the chip reads
        }

        private static TakeCell CellFor(StudentObservation o)
        {
            if (o == null) return new TakeCell { Key = "", Text = "\u2014" };          // not in the meeting then
            if (o.CameraOff) return new TakeCell { Key = "offcam", Text = EmotionPalette.Label("offcam") };
            if (o.NoFaceFound || string.IsNullOrEmpty(o.Label))
                return new TakeCell { Key = "unclear", Text = Loc.T("No face", "Tak terdeteksi") };
            return new TakeCell { Key = o.Label, Text = EmotionPalette.Label(o.Label) };
        }

        /// Students down the side, one column per take, each cell the label
        /// that take predicted. Off-camera students read "Off cam".
        private void BuildStudentsView(Panel body, List<SlideRecord> takes, int nameCol, int takeCol)
        {
            // Students keyed by display name rather than uid: Zoom hands out
            // a new uid on every rejoin, and a student who dropped and came
            // back is still one row to the teacher.
            var order = new List<string>();
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var cells = new Dictionary<string, StudentObservation[]>(StringComparer.OrdinalIgnoreCase);
            for (int t = 0; t < takes.Count; t++)
            {
                if (takes[t].Students == null) continue;
                foreach (var o in takes[t].Students)
                {
                    string name = string.IsNullOrWhiteSpace(o.Name) ? "user" + o.Uid : o.Name.Trim();
                    if (!cells.ContainsKey(name))
                    {
                        cells[name] = new StudentObservation[takes.Count];
                        names[name] = name;
                        order.Add(name);
                    }
                    // Two tiles for one name in one take: keep the one that
                    // actually got a label.
                    var have = cells[name][t];
                    if (have == null || (string.IsNullOrEmpty(have.Label) && !string.IsNullOrEmpty(o.Label)))
                        cells[name][t] = o;
                }
            }

            if (order.Count == 0)
            {
                body.Controls.Add(new Label
                {
                    Text = Loc.T("No per-student results for this slide. It was saved before Attentio kept track of who was who - open the overall evaluation instead.",
                                 "Belum ada hasil per mahasiswa untuk slide ini. Slide ini tersimpan sebelum Attentio mencatat siapa yang mana - buka evaluasi keseluruhan."),
                    Dock = DockStyle.Top, Height = Px(80, _scale),
                    Font = new Font("Segoe UI", 8.5f),
                    ForeColor = Theme.Muted,
                });
                return;
            }

            order.Sort(StringComparer.CurrentCultureIgnoreCase);

            int headH = Px(26, _scale);
            int rowH = Px(40, _scale);
            int tableW = nameCol + takes.Count * takeCol;

            var caption = new Label
            {
                Text = order.Count + Loc.T(order.Count == 1 ? " STUDENT" : " STUDENTS", " MAHASISWA"),
                Left = 0, Top = 0, Width = body.Width, Height = Px(18, _scale),
                Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
                ForeColor = Theme.MutedStrong,
            };
            body.Controls.Add(caption);

            // Scrolls both ways: down for a big class, across for a long
            // slide with many takes.
            var scroller = new Panel
            {
                Left = 0, Top = caption.Bottom + Px(6, _scale),
                Width = body.Width, Height = body.Height - caption.Bottom - Px(6, _scale),
                AutoScroll = true,
                BackColor = Theme.Surface,
            };
            body.Controls.Add(scroller);

            var table = new Panel
            {
                Left = 0, Top = 0,
                Width = Math.Max(tableW, scroller.ClientSize.Width - Px(2, _scale)),
                Height = headH + order.Count * rowH,
                BackColor = Theme.Surface,
            };
            typeof(Panel).GetProperty("DoubleBuffered",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(table, true, null);

            table.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var headFont = new Font("Segoe UI", 7.5f * _scale, FontStyle.Bold))
                using (var nameFont = new Font("Segoe UI", 8.5f * _scale, FontStyle.Bold))
                using (var chipFont = new Font("Segoe UI", 7.5f * _scale, FontStyle.Bold))
                using (var chipFontSmall = new Font("Segoe UI", 6.5f * _scale, FontStyle.Bold))
                using (var divider = new Pen(Theme.Divider))
                {
                    var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis;
                    TextRenderer.DrawText(g, Loc.T("STUDENT", "MAHASISWA"), headFont,
                        new Rectangle(0, 0, nameCol, headH), Theme.MutedStrong, flags | TextFormatFlags.Left);
                    for (int t = 0; t < takes.Count; t++)
                    {
                        TextRenderer.DrawText(g, Loc.T("TAKE ", "AMBIL ") + (t + 1), headFont,
                            new Rectangle(nameCol + t * takeCol, 0, takeCol, headH), Theme.MutedStrong,
                            flags | TextFormatFlags.HorizontalCenter);
                    }
                    g.DrawLine(divider, 0, headH - 1, table.Width, headH - 1);

                    for (int r = 0; r < order.Count; r++)
                    {
                        int y = headH + r * rowH;
                        TextRenderer.DrawText(g, names[order[r]], nameFont,
                            new Rectangle(0, y, nameCol - Px(8, _scale), rowH), Theme.Ink, flags | TextFormatFlags.Left);

                        var row = cells[order[r]];
                        for (int t = 0; t < takes.Count; t++)
                        {
                            var cell = CellFor(row[t]);
                            var chip = new Rectangle(nameCol + t * takeCol + Px(4, _scale), y + Px(8, _scale),
                                                     takeCol - Px(8, _scale), rowH - Px(16, _scale));
                            if (cell.Key.Length == 0)
                            {
                                TextRenderer.DrawText(g, cell.Text, chipFont, chip, Theme.Faint,
                                    flags | TextFormatFlags.HorizontalCenter);
                                continue;
                            }
                            var style = EmotionPalette.Style(cell.Key);
                            using (var path = UiPaint.RoundedRect(chip, chip.Height / 2))
                            using (var bg = new SolidBrush(style.Bg))
                                g.FillPath(bg, path);
                            // A longer label ("Tak terdeteksi") steps down a
                            // size rather than being cut off with an ellipsis.
                            var font = TextRenderer.MeasureText(g, cell.Text, chipFont).Width > chip.Width - Px(6, _scale)
                                ? chipFontSmall : chipFont;
                            TextRenderer.DrawText(g, cell.Text, font, chip, style.Text,
                                flags | TextFormatFlags.HorizontalCenter);
                        }
                        if (r < order.Count - 1)
                            g.DrawLine(divider, 0, y + rowH - 1, table.Width, y + rowH - 1);
                    }
                }
            };
            scroller.Controls.Add(table);
        }

        /// The class-level summary for the whole slide: donut, breakdown
        /// and trend, summed over every take.
        private void BuildOverallView(Panel body, SlideRecord record)
        {
            int inner = body.Width;
            var ranked = record.Counts.OrderByDescending(k => k.Value).ToList();
            var dominantKv = record.Dominant;
            int domPct = record.Total > 0 ? (int)Math.Round(dominantKv.Value * 100.0 / record.Total) : 0;

            var lblCount = new Label
            {
                Text = record.Total + Loc.T(" observations across all takes", " observasi dari semua pengambilan"),
                Left = 0, Top = 0, Width = inner, Height = Px(18, _scale),
                Font = new Font("Segoe UI", 7.75f),
                ForeColor = Theme.Muted,
                TextAlign = ContentAlignment.MiddleCenter,
            };
            body.Controls.Add(lblCount);

            // Donut, matching SlideDetail.dc.html's conic ring - GDI+ has no
            // conic gradient, so it's drawn as pie slices with a hole.
            int donutSize = Px(148, _scale);
            var donut = new Panel
            {
                Left = (inner - donutSize) / 2, Top = Px(26, _scale),
                Width = donutSize, Height = donutSize,
            };
            donut.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                float startAngle = -90f;
                if (record.Total > 0)
                {
                    foreach (string key in EmotionPalette.Order)
                    {
                        int count;
                        if (!record.Counts.TryGetValue(key, out count) || count <= 0) continue;
                        float sweep = count * 360f / record.Total;
                        using (var b = new SolidBrush(EmotionPalette.For(key)))
                            g.FillPie(b, 0, 0, donut.Width - 1, donut.Height - 1, startAngle, sweep);
                        startAngle += sweep;
                    }
                }
                else
                {
                    using (var b = new SolidBrush(Theme.BorderSoft))
                        g.FillEllipse(b, 0, 0, donut.Width - 1, donut.Height - 1);
                }

                int hole = (int)Math.Round(donut.Width * 0.135);
                using (var b = new SolidBrush(Theme.Surface))
                    g.FillEllipse(b, hole, hole, donut.Width - 1 - hole * 2, donut.Height - 1 - hole * 2);

                using (var pctFont = new Font("Segoe UI", 15f * _scale, FontStyle.Bold))
                using (var lblFont = new Font("Segoe UI", 8f * _scale))
                {
                    TextRenderer.DrawText(g, domPct + "%", pctFont,
                        new Rectangle(0, donut.Height / 2 - Px(22, _scale), donut.Width, Px(28, _scale)),
                        Theme.Ink, TextFormatFlags.HorizontalCenter);
                    TextRenderer.DrawText(g, EmotionPalette.Label(dominantKv.Key).ToLowerInvariant(), lblFont,
                        new Rectangle(0, donut.Height / 2 + Px(6, _scale), donut.Width, Px(18, _scale)),
                        Theme.Muted, TextFormatFlags.HorizontalCenter);
                }
            };
            body.Controls.Add(donut);

            // --- Breakdown rows, each tinted with its own class colour,
            // scrolling if the list runs long.
            int rowsTop = donut.Top + donutSize + Px(16, _scale);
            int rowH = Px(34, _scale);
            int rowGap = Px(6, _scale);
            int rowsContentH = Math.Max(0, ranked.Count * (rowH + rowGap) - rowGap);
            int trendBlockH = Px(96, _scale);
            int footerBlockH = Px(64, _scale);
            int rowsRoom = Math.Max(Px(80, _scale), body.Height - rowsTop - trendBlockH - footerBlockH);
            int rowsH = Math.Min(rowsContentH, rowsRoom);

            var rowsHost = new Panel
            {
                Left = 0, Top = rowsTop, Width = inner, Height = rowsH,
                BackColor = Theme.Surface,
                AutoScroll = rowsContentH > rowsRoom,
            };

            int y = 0;
            foreach (var kv in ranked)
            {
                int pct = record.Total > 0 ? (int)Math.Round(kv.Value * 100.0 / record.Total) : 0;
                var style = EmotionPalette.Style(kv.Key);
                string label = EmotionPalette.Label(kv.Key);
                string value = pct + "%  \u00b7  " + kv.Value;

                var row = new Panel
                {
                    Left = 0, Top = y, Width = inner - Px(6, _scale), Height = rowH,
                    BackColor = Theme.Surface,
                };
                row.Paint += (s, e) =>
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, row.Width - 1, row.Height - 1), Px(8, _scale)))
                    using (var bg = new SolidBrush(style.Bg))
                        g.FillPath(bg, path);

                    int dot = Px(8, _scale);
                    using (var b = new SolidBrush(style.Dot))
                        g.FillEllipse(b, Px(12, _scale), (row.Height - dot) / 2, dot, dot);

                    using (var font = new Font("Segoe UI", 8.5f * _scale, FontStyle.Bold))
                    {
                        TextRenderer.DrawText(g, label, font,
                            new Rectangle(Px(28, _scale), 0, row.Width - Px(120, _scale), row.Height),
                            style.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                        TextRenderer.DrawText(g, value, font,
                            new Rectangle(row.Width - Px(108, _scale), 0, Px(96, _scale), row.Height),
                            style.Text, TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    }
                };
                rowsHost.Controls.Add(row);
                y += rowH + rowGap;
            }
            body.Controls.Add(rowsHost);

            // --- Real trend: this slide's dominant class across up to the
            // last four slides, not the mockup's demo bars.
            var recent = Slides.Where(s => s.Id <= record.Id).OrderByDescending(s => s.Id).Take(4).Reverse().ToList();
            int trendTop = rowsTop + rowsH + Px(18, _scale);

            var lblTrendLabel = new Label
            {
                Text = Loc.T("TREND  \u00b7  ", "TREN  \u00b7  ") + EmotionPalette.Label(dominantKv.Key).ToUpperInvariant(),
                Left = 0, Top = trendTop, Width = inner, Height = Px(16, _scale),
                Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
                ForeColor = Theme.MutedStrong,
            };

            int barsH = Px(48, _scale);
            var trendPanel = new Panel
            {
                Left = 0, Top = trendTop + Px(20, _scale), Width = inner, Height = barsH,
                BackColor = Theme.Surface,
            };
            trendPanel.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (recent.Count == 0) return;
                int n = recent.Count;
                int gap = Px(5, _scale);
                // Never let a lone slide stretch into one giant slab.
                int barW = Math.Min(Px(72, _scale), (trendPanel.Width - gap * (n - 1)) / n);
                int x = 0;
                for (int i = 0; i < n; i++)
                {
                    var rec = recent[i];
                    int v;
                    if (rec.Counts == null || !rec.Counts.TryGetValue(dominantKv.Key, out v)) v = 0;
                    int barPct = rec.Total > 0 ? (int)Math.Round(v * 100.0 / rec.Total) : 0;
                    int h = Math.Max(Px(4, _scale), (int)Math.Round(trendPanel.Height * Math.Min(1.0, barPct / 100.0)));
                    Color c = i == n - 1
                        ? EmotionPalette.For(dominantKv.Key)
                        : Color.FromArgb(0x7A, EmotionPalette.For(dominantKv.Key));
                    using (var path = UiPaint.RoundedRect(new Rectangle(x, trendPanel.Height - h, barW, h), Px(3, _scale)))
                    using (var b = new SolidBrush(c))
                        g.FillPath(b, path);
                    x += barW + gap;
                }
            };

            var lblTrendCaption = new Label
            {
                Text = recent.Count > 1
                    ? EmotionPalette.Label(dominantKv.Key) + Loc.T(" across the last ", " di ") + recent.Count
                        + Loc.T(" slides", " slide terakhir")
                    : Loc.T("Only one slide so far this session",
                            "Baru satu slide di sesi ini"),
                Left = 0, Top = trendTop + Px(20, _scale) + barsH + Px(6, _scale),
                Width = inner, Height = Px(18, _scale),
                Font = new Font("Segoe UI", 7.5f),
                ForeColor = Theme.Muted,
            };

            var btnAll = new RoundedButton
            {
                Text = Loc.T("View all slides", "Lihat semua slide"),
                Left = 0, Top = lblTrendCaption.Top + lblTrendCaption.Height + Px(16, _scale),
                Width = inner, Height = Px(40, _scale),
                CornerRadius = Px(10, _scale),
                DesignBackColor = Theme.Surface,
                BorderColor = Theme.BorderSoft,
                BorderThickness = 1,
                HoverBackColor = Theme.Hover,
                ForeColor = Theme.InkSoft,
                Font = new Font("Segoe UI", 9f),
            };
            btnAll.Click += (s, e) => CloseDetail();

            body.Controls.Add(lblTrendLabel);
            body.Controls.Add(trendPanel);
            body.Controls.Add(lblTrendCaption);
            body.Controls.Add(btnAll);
        }

        /// Slides the panel in from the right edge, the way the mockup's
        /// att-panel-in keyframe does. WinForms has no transitions, so this
        /// eases Left over ~280ms on a timer.
        private void StartDetailSlide(int panelW)
        {
            StopDetailSlide();
            int target = Math.Max(0, Width - panelW);
            int from = Width;
            int step = 0;
            const int steps = 18;

            _slideTimer = new System.Windows.Forms.Timer { Interval = 15 };
            _slideTimer.Tick += (s, e) =>
            {
                if (_detailPanel == null) { StopDetailSlide(); return; }
                step++;
                double t = Math.Min(1.0, step / (double)steps);
                double eased = 1 - Math.Pow(1 - t, 3);   // ease-out, like the design's curve
                _detailPanel.Left = from + (int)Math.Round((target - from) * eased);
                if (t >= 1.0) StopDetailSlide();
            };
            _slideTimer.Start();
        }

        private void StopDetailSlide()
        {
            if (_slideTimer == null) return;
            _slideTimer.Stop();
            _slideTimer.Dispose();
            _slideTimer = null;
        }

        /// Fades the cards behind the panel. The old approach used a
        /// Dock=Fill panel with a translucent BackColor, but WinForms
        /// ignores alpha on a control's BackColor and painted it solid -
        /// which is why the whole board went flat grey.
        private void SetCardsDimmed(bool dimmed)
        {
            foreach (SlideCard card in _grid.Controls.OfType<SlideCard>())
            {
                card.Dimmed = dimmed;
                card.Invalidate();
            }
        }

        /// Tears down the panel's controls without the rest of closing -
        /// used when the panel is rebuilt in place (view switch, new take).
        private void DisposeDetailPanel()
        {
            StopDetailSlide();
            _detailPanel?.Dispose();
            _detailPanel = null;
        }

        private void CloseDetail()
        {
            bool wasOpen = _detailPanel != null;
            DisposeDetailPanel();
            _detailRecord = null;
            _detailOverall = false;
            if (!wasOpen) return;

            SetCardsDimmed(false);
            bool live = _mode == DashboardMode.JoinedWaiting || _mode == DashboardMode.Active;
            _btnLeave.Visible = live;
            _btnContinue.Visible = live;
            PositionFloatingLeave();
        }
    }
}
