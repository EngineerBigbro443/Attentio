// Simplest-possible teacher-facing shell: type a meeting ID + passcode,
// click Join. The app authenticates to the Zoom SDK on startup (generating
// its own JWT - no separate script, no pasted token) and only joins an
// actual meeting once the teacher clicks the button.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using ZOOM_SDK_DOTNET_WRAP;

namespace Attentio
{
    public class MainForm : Form
    {
        // Used to hide the Zoom SDK's own meeting window once we're joined -
        // the teacher only sees their own Zoom window + this small app, not
        // a second full Zoom UI. Raw video subscription (step 2, next
        // session) is independent of this window's visibility.
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        private const int SW_HIDE = 0;

        // We used to ShowWindow(SW_HIDE) the Zoom meeting window so the
        // teacher only sees their own Zoom window. That turned out to also
        // stop DWM from compositing it at all, so PrintWindow captured solid
        // black (confirmed - captures/page_1.png came back all-black).
        // Fix: keep the window "visible" but move it far off any monitor's
        // visible area instead. DWM keeps rendering it normally, the teacher
        // never sees it on screen, and PrintWindow gets real content.
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const int OFFSCREEN_X = -32000;
        private const int OFFSCREEN_Y = -32000;
        // A real, on-monitor position. Zoom's video swap-chain apparently
        // needs to actually be within real screen bounds to present frames
        // at all - being "foreground" (SetForegroundWindow) while still
        // sitting at the off-screen coordinates above was NOT enough; we
        // got solid black/white captures either way. So during capture we
        // briefly move the window here, then back off-screen when done.
        private const int ONSCREEN_X = 0;
        private const int ONSCREEN_Y = 0;

        // --- Where the Zoom window goes during capture --------------------
        // Default: the virtual display, if one is attached. The window has
        // to sit inside real screen bounds for Zoom's swap chain to present
        // frames at all (off-screen and hidden both gave solid black), but
        // "real screen bounds" does not have to mean the monitor the
        // teacher is looking at - which is the entire point of the Virtual
        // Display Driver the Settings screen manages. With no second
        // display attached it falls back to the primary monitor and the
        // window flashes, same as before.
        //
        // The two numbered modes below predate the driver. They are the
        // experiments that established the behaviour above and are kept so
        // the results stay reproducible for the write-up:
        //   ATTENTIO_CAPTURE_TEST=1 - keep the window on the PRIMARY monitor
        //     but skip SetForegroundWindow/BringWindowToTop entirely, using
        //     HWND_TOPMOST + SWP_NOACTIVATE instead. Tests whether the
        //     swap-chain just needs to be unoccluded/on-screen, or whether
        //     true OS-level foreground focus (stealing the teacher's
        //     keyboard focus) is specifically required.
        //   ATTENTIO_CAPTURE_TEST=2 - position the window on a SECOND real
        //     monitor if one is attached (Screen.AllScreens[1]), still with
        //     no focus steal. If this captures real (non-black) frames, a
        //     software virtual display (no driver needed to test, just an
        //     actual second monitor/dummy plug) would plausibly work exactly
        //     the same way, before we invest in building an IDD driver.
        // Output goes to captures_test1/ or captures_test2/ so it never mixes
        // with the real captures/ folder Run Vision reads from.
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);

        // Used by the gallery-page capture pipeline: PrintWindow grabs a
        // window's current rendered content into a bitmap we provide, even
        // when the window is hidden - PW_RENDERFULLCONTENT is specifically
        // the flag needed for hardware-accelerated (DirectX) content, which
        // is how Zoom renders video tiles.
        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hWnd, IntPtr hdcBlt, uint nFlags);
        private const uint PW_RENDERFULLCONTENT = 0x00000002;

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private PictureBox picLogo;
        private PromptTextBox txtMeetingId;
        private PromptTextBox txtPasscode;
        private RoundedInputPanel pnlMeetingId;
        private RoundedInputPanel pnlPasscode;
        private RoundedButton btnJoin;
        private Label lblStatus;
        private LinkLabel lnkSettings;
        private AppSettings _appSettings;
        private Panel _pnlJoinScreen;
        private Panel _pnlAppShell;
        private Panel _pnlContent;
        private SidebarNav _sidebar;
        private MeetingDashboardPanel _dashboard;
        private EvaluationLogPanel _logPanel;
        private SettingsPanel _settingsPanel;
        /// The session currently being recorded (named in the log screen,
        /// or auto-created if the teacher joins without naming one). Saved
        /// to the log once the meeting ends with at least one capture.
        private SessionRecord _activeSession;
        private bool _inMeeting;
        private readonly List<SlideRecord> _slides = new List<SlideRecord>();
        private DateTime _meetingStartedAt;
        private System.Windows.Forms.Timer _elapsedTimer;
        private string _currentMeetingId = "";
        /// True only between pressing Leave and the next join. The Zoom SDK
        /// reports a crash, a lost network and a deliberate Leave through
        /// the same status callback, so without this the app cannot tell
        /// "the teacher is done" from "the meeting fell over" - and those
        /// want opposite things: the log, or a way back in.
        private bool _leavingDeliberately;
        private CaptureOverlayForm _overlay;

        // --- Slide segments ------------------------------------------
        // A segment is one span of the lecture between the teacher
        // pressing play and pressing pause - in practice, one slide. The
        // app samples the room on an interval inside it, and the segment
        // (not the whole lecture) is the unit an attention percentage is
        // computed over: "they drifted during slide 4" is something a
        // teacher can act on, a single figure for ninety minutes is not.
        private System.Windows.Forms.Timer _segmentTimer;
        private int _segmentId;
        private bool _segmentRunning;
        private DateTime _segmentStartedAt;

        /// Guards against a slow cycle still running when the next tick
        /// arrives. Gemini can take several seconds and the interval is
        /// minutes, but a stalled network must never stack two pipelines
        /// on the same capture folder.
        private bool _captureInFlight;

        /// uid -> display name, as Zoom reported it at the last capture.
        /// Held here rather than written into the capture filenames: the
        /// screenshots are the sensitive artefact, and a numeric uid is a
        /// far better thing to have sitting in that folder than a real
        /// student's name. Names are resolved for display only.
        private readonly Dictionary<uint, string> _captureNames = new Dictionary<uint, string>();

        /// Students whose camera was off at the last capture, straight
        /// from the SDK. This is not inferred from the image - a face the
        /// detector misses in a dark room is a different thing from a
        /// camera that is switched off, and they are kept apart.
        private readonly List<uint> _offCamUids = new List<uint>();

        /// Face crops from the last vision run, in composite-grid order:
        /// crop_paths[i] is tile i+1, which is the tile gemini.rs labels
        /// as tile_index i+1. This is the whole of the uid -> label
        /// mapping; it was always being returned, just never read.
        private List<string> _lastCropPaths = new List<string>();

        /// uid -> a 32x32 greyscale thumbnail of that student's last face
        /// crop. Thumbnails, not the crops themselves: a kilobyte each,
        /// it survives the capture purge without keeping an image of
        /// anyone, and at that size a one or two pixel wobble in the
        /// detector's box barely moves the numbers.
        private readonly Dictionary<uint, byte[]> _signatures = new Dictionary<uint, byte[]>();

        /// uid -> how many consecutive captures have come back
        /// near-identical for that student.
        private readonly Dictionary<uint, int> _staticStreak = new Dictionary<uint, int>();

        /// True while a capture is running unattended. Modal dialogs are
        /// suppressed for the duration: a MessageBox from a background
        /// timer would sit on the teacher's screen mid-lecture with nobody
        /// expecting it, and block every later capture behind it.
        private bool _autoMode;
        // Promoted to fields (rather than BuildUi()-local vars) purely so
        // ApplyPaletteAndLanguage() can restyle/retext them later without
        // re-running BuildUi() itself - a full rebuild would also wipe the
        // live auth/status state MainForm_Load and the SDK callbacks own.
        private Label lblTitle;
        private Label lblSubtitle;
        private Label lblMeetingLabel;
        private Label lblPasscodeLabel;
        private Panel pnlTopRule;
        private Panel _pnlStatusPill;
        private string _statusPillText = "";
        private Color _statusPillFg = Theme.MutedStrong;
        private Color _statusPillDot = Theme.Faint;
        private Label _lblJoinHeading;
        private Panel _pnlJoinCard;
        private Panel _pnlClassBadge;
        private string _joinBadgeText = "";
        private readonly Dictionary<Control, Rectangle> _joinDesignBounds = new Dictionary<Control, Rectangle>();
        private readonly Dictionary<Control, float> _joinDesignFontSize = new Dictionary<Control, float>();
        private float _joinScale = 1f;
        private Label _lblVersionFooter;
        private Color _statusPillBg = Theme.HoverStrong;
        private Color _statusPillBorder = Theme.Border;
        private Panel _pnlLoadingScreen;
        private WigglingMascot _mascot;
        private Label _lblLoadingStatus;
        private Panel _pnlSweepTrack;
        private Panel _pnlSweepFill;
        private System.Windows.Forms.Timer _sweepTimer;
        private int _sweepX;
        private readonly DateTime _loadingStartedAt = DateTime.Now;
        private System.Windows.Forms.Timer _loadingHoldTimer;
        private Action _pendingAfterLoading;
        /// The splash gets a floor on its time so startup doesn't flash past
        /// it on a machine where the SDK authenticates instantly.
        private const int MinimumLoadingMs = 7000;

        // The palette lives in Theme now, so every screen reads the same
        // tokens and a Light/Dark switch reaches all of them. These stay
        // as the names the join form was written against; they just read
        // through, so each one picks up the current theme on every use.
        private Color BrandBlue { get { return Theme.Brand; } }
        private Color BrandBlueDark { get { return Theme.BrandHover; } }
        private Color InkNavy { get { return Theme.Ink; } }
        private Color MutedGray { get { return Theme.MutedStrong; } }
        private Color PageBg { get { return Theme.PageBg; } }
        private Color CardBorder { get { return Theme.Border; } }
        private Color DividerColor { get { return Theme.Divider; } }
        private Color InputBg { get { return Theme.InputBg; } }

        /// Kept as a one-liner so the call sites read the same as before;
        /// the palette itself is Theme's. Restyling the controls that were
        /// already built is ApplyPaletteAndLanguage()'s job.
        private void SetPaletteForTheme(bool dark) { Theme.Apply(dark); }

        /// Reads through to Loc, which the panels share. Kept as a local
        /// name so the join form's own calls read the way they always did.
        private string T(string en, string id) => Loc.T(en, id);

        // Cached from the last successful Run Vision click, so Classify
        // doesn't need to re-run the pipeline or re-parse its own JSON -
        // these are exactly the grid_cols/grid_rows/tile_w/tile_h/
        // faces_accepted fields PipelineResult (Rust) reports, describing
        // the exact geometry composite_grid.png was actually built with.
        private string _lastCompositePath;
        private int _lastNumTiles;
        private uint _lastGridCols;
        private uint _lastGridRows;
        private uint _lastTileW;
        private uint _lastTileH;

        private IMeetingServiceDotNetWrap meetingService;
        private IAuthServiceDotNetWrap authService;
        private bool authenticated = false;

        // Zoom SDK MeetingFailCode -> plain-language reason (same codes your
        // friend's zoom_bot.py already translates for his dashboard).
        private static readonly Dictionary<int, string> JoinFailHints = new Dictionary<int, string>
        {
            { 4, "wrong passcode" },
            { 7, "meeting hasn't been started by the host yet" },
            { 8, "meeting ID not found" },
            { 13, "meeting restricted by account settings" },
            { 23, "meeting requires participants to be logged in" },
            { 60, "this app can't join meetings outside its own account" },
            { 62, "host doesn't allow participants from outside the account" },
            { 63, "Zoom rejected the bot for this meeting" },
            { 64, "blocked by Zoom account admin" },
            { 82, "private meeting: login required" },
        };

        private static readonly Dictionary<int, string> EndReasons = new Dictionary<int, string>
        {
            { 1, "removed by host" },
            { 2, "meeting ended by host" },
            { 3, "host never started the meeting (timed out)" },
            { 4, "no other participants" },
            { 5, "host started a different meeting" },
            { 6, "free Zoom meeting time limit reached" },
        };

        public MainForm()
        {
            _appSettings = AppSettings.Load();
            Loc.Indonesian = _appSettings.LanguageIsIndonesian;
            SetPaletteForTheme(_appSettings.ThemeIsDark);
            BuildUi();
            Load += MainForm_Load;
        }

        private void BuildUi()
        {
            Text = "Attentio";
            // Design units scaled to this display - the app is DPI-aware
            // now, so a 1040x660 window really is 1040x660 pixels and
            // would come up small on a 150% display without this.
            float formDpi = Dpi.Scale(this);
            Width = (int)Math.Round(1040 * formDpi);
            Height = (int)Math.Round(660 * formDpi);
            FormBorderStyle = FormBorderStyle.Sizable;
            MaximizeBox = true;
            MinimumSize = new Size((int)Math.Round(900 * formDpi), (int)Math.Round(620 * formDpi));
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = PageBg;
            Font = new Font("Segoe UI", 9.5f);

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio.ico");
            if (File.Exists(iconPath))
            {
                try { Icon = new Icon(iconPath); } catch { /* fall back to default icon */ }
            }

            // --- Header: logo + title ------------------------------------
            // --- Header: small logo + wordmark (left), live connection
            // status pill (right). Matches Menu.dc.html's header row, with
            // one deliberate honesty change: the mockup's pill claims
            // "Virtual display connected", but this app has no virtual
            // display driver at all (Settings' "Auto-manage virtual
            // display" toggle is explicitly disabled/untested) - showing
            // that would be a fabricated status. This pill instead reflects
            // the one connection that's actually real: the Zoom SDK auth
            // handshake MainForm_Load/OnAuthenticationReturn perform.
            string logoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "attentio_logo.png");
            picLogo = new PictureBox { Left = 28, Top = 17, Width = 30, Height = 30, SizeMode = PictureBoxSizeMode.Zoom };
            if (File.Exists(logoPath))
            {
                try { picLogo.Image = Image.FromFile(logoPath); } catch { /* no logo file next to exe yet */ }
            }

            lblTitle = new Label
            {
                Text = "Attentio",
                Left = 66,
                Top = 23,
                Width = 200,
                Height = 20,
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = InkNavy,
            };

            // No Anchor here: an anchor's offset is captured when the
            // control is parented, which happens before this panel has its
            // real size - that put the pill ~600px off the right edge.
            // LayoutJoinScreen() positions it against the live width.
            // Text is drawn in Paint rather than by a child Label: a
            // Dock=Fill Label carries an opaque background and was painting
            // flat white over the rounded pill behind it, leaving just the
            // words floating with no capsule.
            _pnlStatusPill = new Panel { Left = 830, Width = 196, Height = 28, Top = 19, BackColor = PageBg };
            _pnlStatusPill.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, _pnlStatusPill.Width - 1, _pnlStatusPill.Height - 1), 999))
                using (var bg = new SolidBrush(_statusPillBg))
                using (var pen = new Pen(_statusPillBorder, 1))
                {
                    g.FillPath(bg, path);
                    g.DrawPath(pen, path);
                }
                int dot = Math.Max(6, _pnlStatusPill.Height / 4);
                using (var brush = new SolidBrush(_statusPillDot))
                    g.FillEllipse(brush, 13, (_pnlStatusPill.Height - dot) / 2, dot, dot);
                using (var font = new Font("Segoe UI", Math.Max(7.5f, _pnlStatusPill.Height * 0.31f), FontStyle.Bold))
                    TextRenderer.DrawText(g, _statusPillText, font,
                        new Rectangle(13 + dot + 7, 0, _pnlStatusPill.Width - (13 + dot + 14), _pnlStatusPill.Height),
                        _statusPillFg, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            };

            // --- Centered join card, matching Menu.dc.html's 420px-wide
            // centered card (no fake "Class 1 . Algebra II" badge - this
            // app has no concept of named classes/periods, just a meeting
            // ID, so that placeholder is left out rather than faked).
            // Everything lives inside _pnlJoinCard at card-relative
            // coordinates, so LayoutJoinScreen() can keep it centred when
            // the window is resized or maximised.
            _pnlJoinCard = new Panel { Width = 420, Height = 372, BackColor = PageBg };

            // The rounded blue class badge above the heading. The mockup
            // hard-codes "Class 1 . Algebra II"; this shows the real name of
            // the session the teacher is about to join with, and hides
            // itself when they're joining without one.
            _pnlClassBadge = new Panel { Left = 0, Top = 0, Width = 420, Height = 24, BackColor = PageBg, Visible = false };
            _pnlClassBadge.Paint += (s, e) =>
            {
                if (string.IsNullOrEmpty(_joinBadgeText)) return;
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var font = new Font("Segoe UI", Math.Max(7.5f, _pnlClassBadge.Height * 0.34f), FontStyle.Bold))
                {
                    Size text = TextRenderer.MeasureText(g, _joinBadgeText, font);
                    int pw = Math.Min(_pnlClassBadge.Width, text.Width + 24);
                    int px = (_pnlClassBadge.Width - pw) / 2;
                    var rect = new Rectangle(px, 0, pw - 1, _pnlClassBadge.Height - 1);
                    using (var path = UiPaint.RoundedRect(rect, 999))
                    using (var bg = new SolidBrush(Theme.SelectedWash))
                    using (var pen = new Pen(Theme.TintBorder(Color.FromArgb(0xDB, 0xEA, 0xFE), Theme.Brand)))
                    {
                        g.FillPath(bg, path);
                        g.DrawPath(pen, path);
                    }
                    TextRenderer.DrawText(g, _joinBadgeText, font, rect, Theme.TintInk(Color.FromArgb(0x1D, 0x4E, 0xD8), Theme.Brand),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
            };

            _lblJoinHeading = new Label
            {
                Text = T("Join the meeting", "Gabung ke rapat"),
                Left = 0,
                Top = 32,
                Width = 420,
                Height = 28,
                TextAlign = ContentAlignment.TopCenter,
                Font = new Font("Segoe UI", 15f, FontStyle.Bold),
                ForeColor = InkNavy,
            };
            lblSubtitle = new Label
            {
                Text = T("Attentio will sit in quietly and start monitoring once connected.", "Attentio akan ikut diam-diam dan mulai memantau begitu terhubung."),
                Left = 0,
                Top = 62,
                Width = 420,
                Height = 34,
                TextAlign = ContentAlignment.TopCenter,
                Font = new Font("Segoe UI", 9f),
                ForeColor = MutedGray,
            };

            // Explicit Height on these two: a Label's default height is ~23px
            // and its background is opaque, so an unsized label here painted
            // a white band straight over the top edge of the input below it.
            lblMeetingLabel = new Label
            {
                Text = T("Meeting ID", "ID Rapat"),
                Left = 0, Top = 108, Width = 200, Height = 16,
                ForeColor = MutedGray,
                Font = new Font("Segoe UI", 8.5f),
            };

            pnlMeetingId = new RoundedInputPanel(isPassword: false) { Left = 0, Top = 126, Width = 420, Height = 44 };
            pnlMeetingId.Prompt = "123 4567 8901";
            txtMeetingId = pnlMeetingId.Input;
            txtMeetingId.ValueColor = InkNavy;

            lblPasscodeLabel = new Label
            {
                Text = T("Passcode", "Kode Sandi"),
                Left = 0, Top = 182, Width = 200, Height = 16,
                ForeColor = MutedGray,
                Font = new Font("Segoe UI", 8.5f),
            };

            pnlPasscode = new RoundedInputPanel(isPassword: true) { Left = 0, Top = 200, Width = 420, Height = 44 };
            pnlPasscode.Prompt = "\u2022\u2022\u2022\u2022\u2022\u2022";
            txtPasscode = pnlPasscode.Input;
            txtPasscode.ValueColor = InkNavy;

            btnJoin = new RoundedButton { Text = T("Join & start monitoring", "Gabung & mulai pantau"), Left = 0, Top = 258, Width = 420, Height = 44 };
            StylePrimaryButton(btnJoin);
            btnJoin.Click += BtnJoin_Click;

            // No Leave button on this screen: the mockup never shows Join
            // and Leave together, because once joined the whole screen is
            // hidden (SetJoinedUi). Leave lives on the in-meeting
            // dashboard, which raises LeaveRequested -> BtnLeave_Click.

            lblStatus = new Label
            {
                Text = T("Starting...", "Memulai..."),
                Left = 0,
                Top = 310,
                Width = 420,
                Height = 32,
                TextAlign = ContentAlignment.TopCenter,
                Font = new Font("Segoe UI", 8f),
                ForeColor = MutedGray,
            };

            // "<- Back to log  .  Settings", as in Menu.dc.html - the log
            // link does something real now that the log screen exists.
            var lnkBackToLog = new LinkLabel
            {
                Text = T("\u2190 Back to log", "\u2190 Kembali ke log"),
                Left = 0,
                Top = 346,
                Width = 196,
                Height = 20,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 8.5f),
                LinkColor = MutedGray,
                ActiveLinkColor = InkNavy,
                VisitedLinkColor = MutedGray,
                LinkBehavior = LinkBehavior.HoverUnderline,
            };
            lnkBackToLog.LinkClicked += (s, e) => ShowLogScreen();

            lnkSettings = new LinkLabel
            {
                Text = T("Settings", "Pengaturan"),
                Left = 224,
                Top = 346,
                Width = 196,
                Height = 20,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 8.5f),
                LinkColor = MutedGray,
                ActiveLinkColor = InkNavy,
                VisitedLinkColor = MutedGray,
                LinkBehavior = LinkBehavior.HoverUnderline,
            };
            lnkSettings.LinkClicked += LnkSettings_LinkClicked;

            _pnlJoinCard.Controls.Add(_pnlClassBadge);
            _pnlJoinCard.Controls.Add(_lblJoinHeading);
            _pnlJoinCard.Controls.Add(lblSubtitle);
            _pnlJoinCard.Controls.Add(lblMeetingLabel);
            _pnlJoinCard.Controls.Add(pnlMeetingId);
            _pnlJoinCard.Controls.Add(lblPasscodeLabel);
            _pnlJoinCard.Controls.Add(pnlPasscode);
            _pnlJoinCard.Controls.Add(btnJoin);
            _pnlJoinCard.Controls.Add(lblStatus);
            _pnlJoinCard.Controls.Add(lnkBackToLog);
            _pnlJoinCard.Controls.Add(lnkSettings);

            // --- Footer: version only. The mockup's "Signed in as
            // teacher@school.edu" has no real counterpart - this app joins
            // meetings "without login", as a bot account, there's no
            // per-teacher identity anywhere in it - so it's left out rather
            // than faked.
            pnlTopRule = new Panel { Left = 0, Top = 628, Width = 1040, Height = 1, BackColor = DividerColor };
            _lblVersionFooter = new Label
            {
                Text = "v0.2.0 \u00b7 AttentioV2",
                Left = 20,
                Top = 634,
                Width = 300,
                Height = 18,
                Font = new Font("Segoe UI", 7.5f),
                ForeColor = Theme.Faint,
            };

            TerminalLog("Gemini activity log - idle.");

            _pnlJoinScreen = new Panel { Dock = DockStyle.Fill, BackColor = PageBg, Visible = false };
            _pnlJoinScreen.Controls.Add(picLogo);
            _pnlJoinScreen.Controls.Add(lblTitle);
            _pnlJoinScreen.Controls.Add(_pnlStatusPill);
            _pnlJoinScreen.Controls.Add(_pnlJoinCard);
            _pnlJoinScreen.Controls.Add(pnlTopRule);
            _pnlJoinScreen.Controls.Add(_lblVersionFooter);
            // Snapshot the 1040x660 design sizes so LayoutJoinScreen can
            // scale back up from them on a bigger window.
            CaptureJoinDesignMetrics(_pnlJoinCard);
            CaptureJoinDesignMetrics(picLogo);
            CaptureJoinDesignMetrics(lblTitle);
            CaptureJoinDesignMetrics(_lblVersionFooter);

            _pnlJoinScreen.Resize += (s, e) => LayoutJoinScreen();
            LayoutJoinScreen();
            UpdateVirtualDisplayPill();

            // --- App shell: the sidebar plus a content area that swaps
            // between the evaluation log and the dashboard. Every screen in
            // the design that shows a sidebar (EvaluationLog, InMeeting*,
            // SlideDetail) lives in here; only the loading splash and the
            // join form sit outside it, exactly as in the mockup.
            _sidebar = new SidebarNav();
            _sidebar.LogClicked += (s, e) => ShowLogScreen();
            _sidebar.MonitorClicked += (s, e) => ShowDashboardScreen();
            _sidebar.SettingsClicked += (s, e) => ShowSettingsScreen();

            _dashboard = new MeetingDashboardPanel();
            _dashboard.ExportRequested += Dashboard_ExportRequested;
            _dashboard.StartCaptureRequested += Dashboard_StartCaptureRequested;
            _dashboard.LeaveRequested += (s, e) => BtnLeave_Click(s, e);
            _dashboard.JoinZoomRequested += (s, e) => ShowJoinScreen();
            _dashboard.RejoinRequested += Dashboard_RejoinRequested;
            // Same action as Start Capture: bring the overlay back without
            // touching the meeting.
            _dashboard.ContinueRequested += Dashboard_StartCaptureRequested;
            _dashboard.CreateClassRequested += (s, e) => ShowLogScreen();

            _logPanel = new EvaluationLogPanel();
            _logPanel.SessionCreated += LogPanel_SessionCreated;
            _logPanel.SessionOpened += LogPanel_SessionOpened;

            _settingsPanel = new SettingsPanel(_appSettings);
            _settingsPanel.SaveRequested += SettingsPanel_SaveRequested;

            _pnlContent = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface };
            _pnlContent.Controls.Add(_dashboard);
            _pnlContent.Controls.Add(_logPanel);
            _pnlContent.Controls.Add(_settingsPanel);

            _pnlAppShell = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Surface, Visible = false };
            _pnlAppShell.Controls.Add(_pnlContent);
            _pnlAppShell.Controls.Add(_sidebar);

            Controls.Add(_pnlAppShell);
            Controls.Add(_pnlJoinScreen);

            _pnlLoadingScreen = BuildLoadingScreen();
            Controls.Add(_pnlLoadingScreen);
        }

        /// Records a control tree's design-time bounds and font sizes, so
        /// ApplyJoinScale can always scale from the original numbers rather
        /// than compounding rounding errors across resizes.
        private void CaptureJoinDesignMetrics(Control root)
        {
            if (root == null) return;
            _joinDesignBounds[root] = root.Bounds;
            if (root.Font != null) _joinDesignFontSize[root] = root.Font.Size;
            foreach (Control child in root.Controls) CaptureJoinDesignMetrics(child);
        }

        private void ApplyJoinScale(float scale)
        {
            // Fonts first: a RoundedInputPanel re-centres its edit control
            // from the font's height when it resizes, so the font has to be
            // right before the bounds change.
            foreach (var pair in _joinDesignFontSize)
            {
                Control control = pair.Key;
                float size = Math.Max(1f, pair.Value * scale);
                if (control.Font != null && Math.Abs(control.Font.Size - size) < 0.05f) continue;
                Font previous = control.Font;
                control.Font = new Font(previous.FontFamily, size, previous.Style);
            }

            foreach (var pair in _joinDesignBounds)
            {
                Control control = pair.Key;
                // Inputs inside a RoundedInputPanel are positioned by the
                // panel itself - scaling them here would just fight it.
                if (control.Parent is RoundedInputPanel) continue;

                Rectangle r = pair.Value;
                if (control == _pnlJoinCard || control == _pnlStatusPill)
                {
                    // Positioned by LayoutJoinScreen; only the size scales.
                    control.Size = new Size((int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale));
                    continue;
                }
                control.Bounds = new Rectangle(
                    (int)Math.Round(r.X * scale), (int)Math.Round(r.Y * scale),
                    (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale));
            }

            _pnlJoinCard.Invalidate(true);
        }

        /// Keeps the join screen's card centred and its header/footer
        /// pinned to the live window size, so the screen survives being
        /// resized or maximised.
        private void LayoutJoinScreen()
        {
            if (_pnlJoinScreen == null || _pnlJoinCard == null) return;
            int w = _pnlJoinScreen.ClientSize.Width;
            int h = _pnlJoinScreen.ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            // The card is drawn at the mockup's 1040x660 scale. On a larger
            // window it would read as a tiny island of UI, so it grows -
            // but only part of the way, and barely past 1.2x. Tracking the
            // window one-for-one made everything look oversized.
            //
            // "Larger" is measured in design units, not raw pixels: on a
            // 150% display every pixel count below has already been
            // multiplied by the DPI factor, so comparing raw pixels to
            // 1040x660 would read as a much bigger window than it is.
            float dpi = Dpi.Scale(this);
            float fit = Math.Min(w / (1040f * dpi), h / (660f * dpi));
            float grow = Math.Max(1f, Math.Min(1f + (fit - 1f) * 0.4f, 1.22f));
            float scale = grow * dpi;
            if (Math.Abs(scale - _joinScale) > 0.01f)
            {
                ApplyJoinScale(scale);
                _joinScale = scale;
            }

            _pnlJoinCard.Left = Math.Max(0, (w - _pnlJoinCard.Width) / 2);
            _pnlJoinCard.Top = Math.Max(64, (h - _pnlJoinCard.Height) / 2);

            if (_pnlStatusPill != null)
            {
                SizeStatusPillToText(scale);
                _pnlStatusPill.Top = (int)Math.Round(19 * scale);
                _pnlStatusPill.Left = Math.Max(240, w - (int)Math.Round(20 * scale) - _pnlStatusPill.Width);
            }
            if (pnlTopRule != null) { pnlTopRule.Width = w; pnlTopRule.Top = h - 32; }
            if (_lblVersionFooter != null) _lblVersionFooter.Top = h - 26;
        }

        /// Matches Main.dc.html: bouncing mascot, title, a sweeping progress
        /// bar, and a live status line - shown while MainForm_Load actually
        /// initializes + authenticates the Zoom SDK, instead of the static
        /// "Connecting to Zoom Meeting SDK..." caption the mockup has (this
        /// one reflects the real step in progress: SDK init, authenticating,
        /// or a real failure message).
        private Panel BuildLoadingScreen()
        {
            var panel = new Panel { Dock = DockStyle.Fill, BackColor = PageBg, Visible = true };

            // Design units -> real pixels for this display (see Dpi).
            float d = Dpi.Scale(this);
            Func<float, int> P = v => (int)Math.Round(v * d);

            var center = new Panel { Width = P(320), Height = P(292) };
            void Recenter()
            {
                center.Left = Math.Max(0, (panel.Width - center.Width) / 2);
                center.Top = Math.Max(0, (panel.Height - center.Height) / 2);
            }
            panel.Resize += (s, e) => Recenter();

            // The mascot from the design, wiggling on Main.dc.html's own
            // keyframes (lift + tilt), drawn nearest-neighbour so the pixel
            // art stays crisp.
            string mascotPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "assets", "attentio_mascot.png");
            _mascot = new WigglingMascot { Left = P(80), Top = 0, Width = P(180), Height = P(180) };
            if (File.Exists(mascotPath))
            {
                try { _mascot.Image = Image.FromFile(mascotPath); } catch { /* no mascot file next to exe yet */ }
            }

            var lblLoadTitle = new Label
            {
                Text = "Attentio", Left = 0, Top = P(182), Width = P(320), Height = P(34),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 18f, FontStyle.Bold), ForeColor = InkNavy,
            };
            var lblLoadSubtitle = new Label
            {
                Text = T("Classroom attention monitoring", "Deteksi engagement mahasiswa, otomatis dan anonim"),
                Left = 0, Top = P(214), Width = P(320), Height = P(20),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 8.5f), ForeColor = MutedGray,
            };

            _pnlSweepTrack = new Panel { Left = P(50), Top = P(250), Width = P(220), Height = P(3), BackColor = Theme.BorderSoft };
            _pnlSweepFill = new Panel { Left = 0, Top = 0, Width = P(60), Height = P(3), BackColor = BrandBlue };
            _pnlSweepTrack.Controls.Add(_pnlSweepFill);

            _lblLoadingStatus = new Label
            {
                Text = T("Starting...", "Memulai..."), Left = 0, Top = P(262), Width = P(320), Height = P(20),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 8f), ForeColor = Theme.Muted,
            };

            center.Controls.Add(_mascot);
            center.Controls.Add(lblLoadTitle);
            center.Controls.Add(lblLoadSubtitle);
            center.Controls.Add(_pnlSweepTrack);
            center.Controls.Add(_lblLoadingStatus);

            var lblFooter = new Label
            {
                Text = "v0.2.0 \u00b7 AttentioV2", Dock = DockStyle.Bottom, Height = P(30),
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 7.5f), ForeColor = Theme.Faint,
            };

            panel.Controls.Add(center);
            panel.Controls.Add(lblFooter);
            Recenter();

            _mascot.Start();

            _sweepTimer = new System.Windows.Forms.Timer { Interval = 16 };
            _sweepTimer.Tick += (s, e) =>
            {
                _sweepX += Math.Max(1, P(6));
                if (_sweepX > _pnlSweepTrack.Width) _sweepX = -_pnlSweepFill.Width;
                _pnlSweepFill.Left = _sweepX;
            };
            _sweepTimer.Start();

            return panel;
        }

        /// The join screen's pill reports the thing the capture pipeline
        /// actually depends on: whether a second display is attached for the
        /// Zoom window to be parked on while it's grabbed. A virtual-display
        /// driver or a dummy plug presents itself to Windows as exactly that
        /// - an extra Screen - so this is a real check, not a decoration.
        /// Zoom's own auth state is reported by the status line and the
        /// sidebar dot instead.
        private void UpdateVirtualDisplayPill()
        {
            if (InvokeRequired) { Invoke(new Action(UpdateVirtualDisplayPill)); return; }
            if (_pnlStatusPill == null) return;

            bool present = false;
            try { present = Screen.AllScreens.Length > 1; }
            catch { /* display enumeration can fail mid session-switch */ }

            if (present)
            {
                _statusPillBg = Theme.TintBg(Color.FromArgb(0xEC, 0xFD, 0xF5), Theme.Good);
                _statusPillBorder = Theme.TintBorder(Color.FromArgb(0xC8, 0xF0, 0xDD), Theme.Good);
                _statusPillDot = Theme.Good;
                _statusPillFg = Theme.TintInk(Color.FromArgb(0x04, 0x78, 0x57), Theme.Good);
                _statusPillText = T("Virtual display connected", "Layar virtual terhubung");
            }
            else
            {
                _statusPillBg = Theme.TintBg(Color.FromArgb(0xFF, 0xFB, 0xEB), Theme.Warn);
                _statusPillBorder = Theme.TintBorder(Color.FromArgb(0xFD, 0xE8, 0xB6), Theme.Warn);
                _statusPillDot = Theme.Warn;
                _statusPillFg = Theme.TintInk(Color.FromArgb(0x92, 0x40, 0x0E), Theme.Warn);
                _statusPillText = T("No virtual display", "Tidak ada layar virtual");
            }

            LayoutJoinScreen();
            _pnlStatusPill.Invalidate();
        }

        private void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            UpdateVirtualDisplayPill();
        }

        /// Student face screenshots never outlive the app.
        ///
        /// captures\ holds one PNG per student per capture, and
        /// captures\vision_output\ holds the cropped-face composite the
        /// model is run on. Those are photographs of identifiable students
        /// in a classroom - the one genuinely sensitive thing Attentio
        /// writes to disk. Nothing downstream needs them: the evaluation
        /// log stores per-expression counts, and the exported report is
        /// text, so an evaluation survives the images being gone.
        ///
        /// Runs at startup as well as on close. A crash, a force-quit or a
        /// power cut skips the close path, and the next launch must not
        /// inherit the last class's faces.
        private static void PurgeCaptureFolders()
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string name in new[] { "captures", "captures_test1", "captures_test2" })
            {
                string dir = Path.Combine(root, name);
                try
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                }
                catch
                {
                    // Held open by a viewer or an antivirus scan. The next
                    // launch tries again, and a capture run clears the
                    // folder before writing into it either way.
                }
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            TaskbarIdentity.Apply(this);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            StopVirtualDisplayIfManaged();
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _segmentRunning = false;
            if (_segmentTimer != null) { _segmentTimer.Stop(); _segmentTimer.Dispose(); _segmentTimer = null; }
            PurgeCaptureFolders();
            base.OnFormClosed(e);
        }

        /// Switches the teacher's chosen virtual display on at startup, if
        /// they asked Attentio to manage it. Runs off the UI thread so the
        /// loading splash keeps animating while Windows brings the device
        /// up (and while the UAC prompt is on screen, if one is needed).
        private void StartVirtualDisplayIfManaged()
        {
            if (!_appSettings.AutoManageVirtualDisplay) return;
            string id = _appSettings.VirtualDisplayInstanceId;
            if (string.IsNullOrEmpty(id)) return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var device = VirtualDisplay.FindByInstanceId(id);
                if (device == null)
                {
                    TerminalLog("Auto-manage: the saved virtual display is no longer attached.");
                    return;
                }
                if (!device.IsDisabled)
                {
                    TerminalLog("Auto-manage: virtual display was already on.");
                    return;
                }

                string error;
                bool ok = VirtualDisplay.SetEnabled(id, true, out error);
                TerminalLog(ok
                    ? "Auto-manage: virtual display turned on."
                    : "Auto-manage: couldn't turn the virtual display on - " + error);
                UpdateVirtualDisplayPill();
            });
        }

        /// Turns it back off on the way out. Deliberately synchronous: the
        /// process is closing, so a background thread would be killed
        /// before Windows finished with the device.
        private void StopVirtualDisplayIfManaged()
        {
            if (!_appSettings.AutoManageVirtualDisplay) return;
            string id = _appSettings.VirtualDisplayInstanceId;
            if (string.IsNullOrEmpty(id)) return;

            try
            {
                var device = VirtualDisplay.FindByInstanceId(id);
                if (device == null || device.IsDisabled) return;

                string error;
                bool ok = VirtualDisplay.SetEnabled(id, false, out error);
                TerminalLog(ok
                    ? "Auto-manage: virtual display turned off."
                    : "Auto-manage: couldn't turn the virtual display off - " + error);
            }
            catch (Exception ex)
            {
                // Never block the app from closing over this.
                TerminalLog("Auto-manage: error while shutting the virtual display down - " + ex.Message);
            }
        }

        /// Width follows the text - a fixed width left the pill stretched
        /// well past its label.
        private void SizeStatusPillToText(float scale)
        {
            if (_pnlStatusPill == null) return;
            _pnlStatusPill.Height = (int)Math.Round(28 * scale);
            int dot = Math.Max(6, _pnlStatusPill.Height / 4);
            using (var g = CreateGraphics())
            using (var font = new Font("Segoe UI", Math.Max(7.5f, _pnlStatusPill.Height * 0.31f), FontStyle.Bold))
            {
                int text = TextRenderer.MeasureText(g, _statusPillText, font).Width;
                _pnlStatusPill.Width = 13 + dot + 7 + text + 14;
            }
        }

        /// Tears down the loading splash once MainForm_Load's SDK init/auth
        /// sequence reaches any terminal state. Stops the animations too -
        /// no reason to keep repainting a hidden screen.
        private void DismissLoadingScreen()
        {
            if (_pnlLoadingScreen != null && _pnlLoadingScreen.Visible)
            {
                _pnlLoadingScreen.Visible = false;
                _mascot?.Stop();
                _sweepTimer?.Stop();

                // The app opens into a full window once it's actually ready
                // to be used; the splash itself stays at the design size.
                WindowState = FormWindowState.Maximized;
            }
        }

        /// Defers `resume` until the splash has had its minimum time on
        /// screen. Returns true when the caller should stand down and let
        /// the timer re-run it later.
        private bool HoldForLoadingScreen(Action resume)
        {
            if (_pnlLoadingScreen == null || !_pnlLoadingScreen.Visible) return false;

            int elapsed = (int)(DateTime.Now - _loadingStartedAt).TotalMilliseconds;
            int remaining = MinimumLoadingMs - elapsed;
            if (remaining <= 0) return false;

            _pendingAfterLoading = resume;
            if (_loadingHoldTimer == null)
            {
                _loadingHoldTimer = new System.Windows.Forms.Timer();
                _loadingHoldTimer.Tick += (s, e) =>
                {
                    _loadingHoldTimer.Stop();
                    Action next = _pendingAfterLoading;
                    _pendingAfterLoading = null;
                    if (next != null) next();
                };
            }
            _loadingHoldTimer.Stop();
            _loadingHoldTimer.Interval = remaining;
            _loadingHoldTimer.Start();
            return true;
        }

        /// The design's landing screen: Loading -> Evaluation Log.
        private void ShowLogScreen()
        {
            if (InvokeRequired) { Invoke(new Action(ShowLogScreen)); return; }
            if (HoldForLoadingScreen(ShowLogScreen)) return;
            DismissLoadingScreen();
            _pnlJoinScreen.Visible = false;
            _pnlAppShell.Visible = true;
            _logPanel.Reload();
            _dashboard.Visible = false;
            _settingsPanel.Visible = false;
            _logPanel.Visible = true;
            _sidebar.SetActive(NavIcon.Log);
        }

        private void ShowDashboardScreen()
        {
            if (InvokeRequired) { Invoke(new Action(ShowDashboardScreen)); return; }
            DismissLoadingScreen();

            // Opening the board with nothing picked used to offer "Join
            // Zoom" under a "No session" header, which asks the teacher to
            // join a meeting with nowhere to file the results. Point them
            // at the log instead. Historical is left alone - that's a saved
            // session being replayed, which has no active class by design.
            // Historical is a saved session being replayed; Disconnected is
            // a live one waiting to be rejoined. Neither is "nothing picked".
            if (!_inMeeting && _activeSession == null
                && _dashboard.Mode != DashboardMode.Historical
                && _dashboard.Mode != DashboardMode.Disconnected)
            {
                _dashboard.SetHeader(T("No class yet", "Belum ada kelas"),
                    T("Create one in the evaluation log to get started", "Buat satu di log evaluasi untuk mulai"));
                _dashboard.SetMode(DashboardMode.NoClass);
            }

            _pnlJoinScreen.Visible = false;
            _pnlAppShell.Visible = true;
            _logPanel.Visible = false;
            _settingsPanel.Visible = false;
            _dashboard.Visible = true;
            _sidebar.SetActive(NavIcon.Monitor);
        }

        /// Settings shares the shell with the other screens rather than
        /// floating as a dialog, the way Settings.dc.html shows it.
        private void ShowSettingsScreen()
        {
            if (InvokeRequired) { Invoke(new Action(ShowSettingsScreen)); return; }
            DismissLoadingScreen();
            _pnlJoinScreen.Visible = false;
            _pnlAppShell.Visible = true;
            _logPanel.Visible = false;
            _dashboard.Visible = false;
            _settingsPanel.Visible = true;
            _sidebar.SetActive(NavIcon.Settings);
        }

        /// The join form (Menu.dc.html) - reached from the empty board's
        /// "Join Zoom" button, not shown at startup.
        private void ShowJoinScreen()
        {
            if (InvokeRequired) { Invoke(new Action(ShowJoinScreen)); return; }
            if (HoldForLoadingScreen(ShowJoinScreen)) return;
            DismissLoadingScreen();
            UpdateJoinBadge();
            UpdateVirtualDisplayPill();
            _pnlAppShell.Visible = false;
            _pnlJoinScreen.Visible = true;
        }

        /// Fills the join card's blue class badge from the session the
        /// teacher is about to join with, or hides it if there isn't one.
        private void UpdateJoinBadge()
        {
            if (_pnlClassBadge == null) return;
            _joinBadgeText = _activeSession != null ? _activeSession.Title() : "";
            _pnlClassBadge.Visible = _joinBadgeText.Length > 0;
            _pnlClassBadge.Invalidate();
        }

        /// The teacher named a new class in the log's add row.
        private void LogPanel_SessionCreated(object sender, NewSessionEventArgs e)
        {
            if (_inMeeting)
            {
                MessageBox.Show(T("Leave the current meeting before starting another session.",
                                  "Keluar dari rapat yang sedang berjalan dulu sebelum memulai sesi lain."),
                    T("New session", "Sesi baru"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _activeSession = new SessionRecord
            {
                ClassName = e.ClassName,
                LectureName = e.LectureName,
                StartedAt = DateTime.Now,
            };
            // Written to the log straight away, so the class shows up the
            // moment it's added rather than only after a meeting ends.
            SessionLog.Upsert(_activeSession);
            _slides.Clear();
            _dashboard.ClearSlides();
            _dashboard.SetHeader(_activeSession.Title(), T("Not joined yet", "Belum tergabung"));
            _dashboard.SetMode(DashboardMode.NoSession);
            ShowDashboardScreen();
        }

        /// A saved row was clicked - replay it on the dashboard, read-only.
        private void LogPanel_SessionOpened(object sender, SessionEventArgs e)
        {
            if (_inMeeting)
            {
                MessageBox.Show(T("Leave the current meeting before opening a saved session.",
                                  "Keluar dari rapat yang sedang berjalan dulu sebelum membuka sesi tersimpan."),
                    T("Open session", "Buka sesi"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _slides.Clear();
            if (e.Session.Slides == null || e.Session.Slides.Count == 0)
            {
                // Nothing captured into it yet - pick it back up as the
                // live session instead of "replaying" an empty one.
                _activeSession = e.Session;
                _dashboard.ClearSlides();
                _dashboard.SetHeader(e.Session.Title(), T("Not joined yet", "Belum tergabung"));
                _dashboard.SetMode(DashboardMode.NoSession);
            }
            else
            {
                _activeSession = null;
                _dashboard.LoadHistorical(e.Session);
            }
            ShowDashboardScreen();
        }

        /// Writes the finished session to the evaluation log. A meeting that
        /// captured nothing isn't worth a row, so it's dropped instead.
        /// Returns whether anything was actually saved.
        /// Updates the session's row in the log with whatever this meeting
        /// produced. The row already exists (it's written when the class is
        /// added), so this is an update, not an insert. Returns whether the
        /// meeting actually captured anything - a session that captured
        /// nothing stays live so the teacher can retry with it.
        /// `keepActive` saves the session but leaves it current, for a
        /// drop we expect to rejoin - the captures are on disk either way,
        /// so a crash during the gap loses nothing.
        private bool SaveActiveSession(bool hadMeeting, bool keepActive = false)
        {
            if (_activeSession == null) return false;

            if (hadMeeting)
            {
                _activeSession.MeetingId = _currentMeetingId;
                _activeSession.DurationSeconds = (int)Math.Max(0, (DateTime.Now - _meetingStartedAt).TotalSeconds);
            }
            _activeSession.Slides = _slides
                .Select(s => new SlideSnapshot
                {
                    Id = s.Id, CapturedAt = s.CapturedAt, Counts = s.Counts,
                    SegmentId = s.SegmentId, Students = s.Students,
                })
                .ToList();
            SessionLog.Upsert(_activeSession);

            bool captured = _activeSession.Slides.Count > 0;
            if (captured)
            {
                TerminalLog("Session saved to the evaluation log: " + _activeSession.Title() +
                            " (" + _activeSession.Slides.Count + " capture(s)).");
                if (!keepActive) _activeSession = null;
            }
            return captured;
        }

        /// Solid brand-blue rounded button, used for the one primary action
        /// in each stage (Join, Classify) so the friendlier v1 UI still has
        /// a clear visual hierarchy instead of every button looking the
        /// same. Matches the mockup's .att-primary (#3b82f6, hover #2f6fde,
        /// radius 10px, white bold text).
        private void StylePrimaryButton(RoundedButton b)
        {
            b.CornerRadius = 10;
            b.DesignBackColor = BrandBlue;
            b.HoverBackColor = BrandBlueDark;
            b.BorderThickness = 0;
            b.ForeColor = Color.White;
            b.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        }

        /// Outline-style rounded button for secondary/step actions (Leave,
        /// Capture, Run Vision). Matches the mockup's bordered secondary
        /// buttons (white fill, #e5e7eb border, #f9fafb hover).
        /// Appends one timestamped line to the terminal panel and scrolls
        /// to the bottom - the Gemini activity log (Rust's GeminiResult.log
        /// / the log array inside a classify error) is dumped here line by
        /// line after the call returns.
        // Gemini activity used to print line-by-line into an on-screen
        // "terminal" TextBox. That panel is gone now (the finished UI design
        // has no visible log surface), so this now appends the same
        // timestamped lines to a plain text log file next to the exe instead -
        // callers are unchanged, they just all funnel into a file now.
        private static readonly object LogFileLock = new object();

        private static string LogFilePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio_log.txt");

        private void TerminalLog(string message)
        {
            if (InvokeRequired) { Invoke(new Action(() => TerminalLog(message))); return; }
            string ts = DateTime.Now.ToString("HH:mm:ss");
            string line = $"[{ts}] {message}" + Environment.NewLine;
            try
            {
                lock (LogFileLock) { File.AppendAllText(LogFilePath, line); }
            }
            catch { /* best-effort logging - never let a disk hiccup break the pipeline */ }
        }

        private void SetStatus(string text)
        {
            if (InvokeRequired) { Invoke(new Action(() => SetStatus(text))); return; }
            lblStatus.Text = text;
            if (_lblLoadingStatus != null) _lblLoadingStatus.Text = text;
        }

        private void SetJoinedUi(bool inMeeting)
        {
            if (InvokeRequired) { Invoke(new Action(() => SetJoinedUi(inMeeting))); return; }
            btnJoin.Enabled = !inMeeting;
            txtMeetingId.Enabled = !inMeeting;
            txtPasscode.Enabled = !inMeeting;
            pnlMeetingId.Enabled = !inMeeting;
            pnlPasscode.Enabled = !inMeeting;
            lnkSettings.Enabled = !inMeeting;
            bool wasInMeeting = _inMeeting;
            _inMeeting = inMeeting;
            _sidebar.SetConnected(inMeeting);

            if (inMeeting)
            {
                // Joining straight from the dashboard without naming a class
                // still gets a session to record into.
                if (_activeSession == null)
                {
                    _activeSession = new SessionRecord { StartedAt = DateTime.Now };
                }
                _activeSession.MeetingId = _currentMeetingId;

                // Rejoining after a drop continues the same session rather
                // than starting a new one: keep the original start time, so
                // the log row still says when the class began.
                bool resuming = _slides.Count > 0;
                if (!resuming) _activeSession.StartedAt = DateTime.Now;
                _leavingDeliberately = false;

                // Window stays a fixed 1040x660 everywhere now (loading,
                // join and in-meeting all share the mockup's canvas size),
                // so there's no more per-state resize here.
                // Backdating the clock by the time already banked keeps the
                // header's elapsed counter - and the duration written back
                // to the log - covering the whole class, not just this leg.
                _meetingStartedAt = DateTime.Now
                    - TimeSpan.FromSeconds(resuming ? Math.Max(0, _activeSession.DurationSeconds) : 0);
                _dashboard.SetHeader(_activeSession.Title(), "");
                // With captures already on the board there is nothing to
                // wait for - go straight back to the live grid.
                _dashboard.SetMode(resuming ? DashboardMode.Active : DashboardMode.JoinedWaiting);
                _dashboard.SetMeetingInfo(_currentMeetingId, TimeSpan.Zero);
                ShowDashboardScreen();
                if (_elapsedTimer == null)
                {
                    _elapsedTimer = new System.Windows.Forms.Timer { Interval = 1000 };
                    _elapsedTimer.Tick += (s, e) =>
                    {
                        _dashboard.SetMeetingInfo(_currentMeetingId, DateTime.Now - _meetingStartedAt);
                        _dashboard.RefreshUpdatedLabel();
                    };
                }
                _elapsedTimer.Start();
            }
            else
            {
                // A single leave produces two status callbacks -
                // DISCONNECTING then ENDED - so this runs twice. The second
                // pass has nothing left to tear down, and must not drag the
                // teacher off whatever screen the first pass landed on.
                if (!wasInMeeting && _activeSession == null) return;
                // The second of those two callbacks, after the first one
                // already parked the board in Disconnected. Running the
                // teardown again here would wipe the captures it just kept.
                if (_dashboard.Mode == DashboardMode.Disconnected) return;

                _elapsedTimer?.Stop();

                // A live segment is cut off, not finished - stop sampling
                // before anything else, and don't summarise a span that
                // was interrupted rather than completed.
                StopSegment(false);

                bool dropped = !_leavingDeliberately && wasInMeeting && _slides.Count > 0;

                // Persist BEFORE clearing - the log row is built from these.
                bool saved = SaveActiveSession(wasInMeeting, keepActive: dropped);

                // Leaving the meeting ends the capture session - don't leave
                // the overlay floating around with a now-meaningless counter.
                if (_overlay != null)
                {
                    // Close() raises FormClosed synchronously, and this
                    // form's FormClosed handler sets _overlay = null - so
                    // reading the field again after Close() hands back
                    // null and Dispose() throws. Take a local reference
                    // and clear the field up front instead.
                    CaptureOverlayForm overlay = _overlay;
                    _overlay = null;
                    overlay.Close();
                    overlay.Dispose();
                    if (!Visible) Show();
                }

                // Zoom went away on its own with work on the board. Leave
                // the captures up and offer a way back in; everything is
                // already written to the log, so closing the app here still
                // loses nothing.
                if (dropped)
                {
                    _dashboard.SetHeader(_activeSession != null ? _activeSession.Title() : "",
                        T("Zoom disconnected \u00b7 captures saved \u00b7 rejoin to carry on",
                          "Zoom terputus \u00b7 tangkapan tersimpan \u00b7 gabung ulang untuk lanjut"));
                    _dashboard.SetMode(DashboardMode.Disconnected);
                    if (!_pnlJoinScreen.Visible) ShowDashboardScreen();
                    return;
                }

                _slides.Clear();
                _dashboard.ClearSlides();

                _dashboard.SetMode(DashboardMode.NoSession);
                if (saved)
                {
                    // A finished session: land back on the log, where its
                    // new row is now waiting.
                    _dashboard.SetHeader(T("No session", "Belum ada sesi"),
                        T("Pick or add one in the evaluation log", "Pilih atau tambahkan di log evaluasi"));
                    ShowLogScreen();
                }
                else
                {
                    // Nothing captured - a failed join, or a meeting left
                    // immediately. Keep whatever class they named and leave
                    // them on the empty board to retry. If the failure came
                    // back while they were still on the join form, stay
                    // there so they can see the reason and fix it.
                    _dashboard.SetHeader(
                        _activeSession != null ? _activeSession.Title() : T("No session", "Belum ada sesi"),
                        _activeSession != null
                            ? T("Not joined yet", "Belum tergabung")
                            : T("Pick or add one in the evaluation log", "Pilih atau tambahkan di log evaluasi"));
                    if (!_pnlJoinScreen.Visible) ShowDashboardScreen();
                }
            }
        }

        private void LnkSettings_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e) => ShowSettingsScreen();

        private void SettingsPanel_SaveRequested(object sender, EventArgs e)
        {
            if (_settingsPanel.Result == null) return;

            // Only the two presentation settings need the screens redone,
            // and redoing them is not free - rebuilding Settings re-queries
            // the display list through PowerShell. A save that only changed
            // the Gemini model should not pay for that.
            bool themeChanged = _appSettings.ThemeIsDark != _settingsPanel.Result.ThemeIsDark;
            bool languageChanged = _appSettings.LanguageIsIndonesian != _settingsPanel.Result.LanguageIsIndonesian;

            _appSettings = _settingsPanel.Result;
            Loc.Indonesian = _appSettings.LanguageIsIndonesian;
            SetPaletteForTheme(_appSettings.ThemeIsDark);
            if (themeChanged || languageChanged) ApplyPaletteAndLanguage(themeChanged, languageChanged);
        }

        private void Dashboard_ExportRequested(object sender, EventArgs e)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                    "attentio_report_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".html");

                var sb = new StringBuilder();
                sb.AppendLine("<!doctype html><html><head><meta charset=\"utf-8\">");
                sb.AppendLine("<title>Attentio report - " + System.Net.WebUtility.HtmlEncode(_currentMeetingId) + "</title>");
                sb.AppendLine("<style>body{font-family:Segoe UI,Arial,sans-serif;max-width:720px;margin:32px auto;color:#111827}" +
                    "table{border-collapse:collapse;width:100%;margin-top:8px}td,th{border:1px solid #e5e7eb;padding:6px 10px;font-size:13px;text-align:left}" +
                    "h1{font-size:20px}h2{font-size:14px;color:#6b7280;margin-top:28px}</style></head><body>");
                sb.AppendLine("<h1>Attentio evaluation report</h1>");
                sb.AppendLine("<p>Meeting " + System.Net.WebUtility.HtmlEncode(_currentMeetingId) +
                    " &middot; generated " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "</p>");

                foreach (var slide in _slides)
                {
                    sb.AppendLine("<h2>Slide " + slide.Id + " &middot; " + slide.CapturedAt.ToString("HH:mm:ss") +
                        " &middot; " + slide.Total + " students</h2>");
                    sb.AppendLine("<table><tr><th>Class</th><th>Count</th><th>Share</th></tr>");
                    foreach (var kv in slide.Counts)
                    {
                        int pct = slide.Total > 0 ? (int)Math.Round(kv.Value * 100.0 / slide.Total) : 0;
                        sb.AppendLine("<tr><td>" + System.Net.WebUtility.HtmlEncode(kv.Key) + "</td><td>" + kv.Value + "</td><td>" + pct + "%</td></tr>");
                    }
                    sb.AppendLine("</table>");
                }
                if (_slides.Count == 0)
                {
                    sb.AppendLine("<p>No slides captured yet this meeting.</p>");
                }
                sb.AppendLine("</body></html>");

                File.WriteAllText(path, sb.ToString());
                // A genuine native PDF would need a PDF-writing library this
                // project doesn't carry yet - this HTML report opens in the
                // default browser, and "Print to PDF" from there covers the
                // same need without adding a new dependency.
                System.Diagnostics.Process.Start(path);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Couldn't write the report: " + ex.Message, "Export report", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// The header's Rejoin / Continue button. After a live drop there
        /// is nothing to do but go to the join form - the session is still
        /// current. A session replayed from the log is read-only though, so
        /// continuing one has to adopt it first: otherwise joining would
        /// start an empty session beside it and the captures on screen
        /// would belong to nothing.
        private void Dashboard_RejoinRequested(object sender, EventArgs e)
        {
            if (_dashboard.Mode == DashboardMode.Historical)
            {
                SessionRecord session = _dashboard.LoadedSession;
                if (session != null)
                {
                    _activeSession = session;
                    _slides.Clear();
                    if (session.Slides != null)
                    {
                        foreach (var snapshot in session.Slides)
                        {
                            // Rebuilt into the live list so the next capture
                            // appends rather than overwriting Slide 01, and
                            // so the save writes the whole class back out.
                            _slides.Add(new SlideRecord
                            {
                                Id = snapshot.Id,
                                CapturedAt = snapshot.CapturedAt,
                                Counts = snapshot.Counts ?? new Dictionary<string, int>(),
                                SegmentId = snapshot.SegmentId,
                                Students = snapshot.Students ?? new List<StudentObservation>(),
                            });
                        }
                    }
                }
            }
            ShowJoinScreen();
        }

        private void Dashboard_StartCaptureRequested(object sender, EventArgs e)
        {
            if (_overlay == null)
            {
                _overlay = new CaptureOverlayForm();
                _overlay.SegmentStarted += Overlay_SegmentStarted;
                _overlay.SegmentEnded += Overlay_SegmentEnded;
                _overlay.RestoreRequested += Overlay_RestoreRequested;
                // Tear the segment down directly rather than through
                // StopSegment: that calls back into the overlay, and this
                // runs while the overlay is already closing.
                _overlay.FormClosed += (s, e2) =>
                {
                    _segmentRunning = false;
                    if (_segmentTimer != null) _segmentTimer.Stop();
                    _overlay = null;
                };
            }
            if (_segmentTimer == null)
            {
                _segmentTimer = new System.Windows.Forms.Timer();
                _segmentTimer.Tick += (sender2, args) => RunSegmentCapture();
            }
            // A replayed session already holds captures from earlier
            // segments; carry on numbering past them rather than reusing
            // an id and merging two different slides into one evaluation.
            if (_slides.Count > 0) _segmentId = Math.Max(_segmentId, _slides.Max(x => x.SegmentId));
            _overlay.Show();
            Hide();
        }

        // --- Slide segments ----------------------------------------------

        /// Which of the seven labels counts toward "focused" in the
        /// segment summary, and which is excluded from the denominator
        /// entirely. Kept here as one definition rather than spread
        /// through the arithmetic: it is a pedagogical choice, not a
        /// technical one, and it is the first thing anyone will question.
        private const string FocusLabel = "focus";

        /// Not one of attentio_vision's seven expression classes: it comes
        /// from the SDK, not the model, and it means the student's camera
        /// was switched off. Kept in the same counts dictionary so it
        /// shows on the same card, but excluded from the focus
        /// denominator - a camera that is off is an absence of evidence,
        /// not evidence of inattention.
        private const string OffCamLabel = "offcam";
        private const string UncountableLabel = "unclear";

        /// Labels that carry no judgement about attention and so cannot
        /// sit in the denominator of a focus percentage.
        private static readonly string[] NotCountedTowardFocus = { UncountableLabel, OffCamLabel };

        /// Below this many samples a percentage is not a measurement, it
        /// is one observation wearing a percent sign.
        private const int MinSamplesForPercentage = 2;

        /// Mean absolute difference, 0-255, below which two successive
        /// crops of the same student count as the same picture.
        ///
        /// Not zero. Exactly identical pixels almost never happen even
        /// for a genuinely frozen frame: the video is re-encoded every
        /// time, so compression noise alone moves a few levels. A real
        /// person, even sitting still, moves far more than this - and
        /// the detector's own box jitters around them, which shifts the
        /// crop and pushes the number up further. A frozen image gets a
        /// steady box and therefore a near-identical crop, so the box
        /// jitter helps rather than hurts.
        ///
        /// Needs tuning against real captures; this is a starting point.
        private const double StaticPixelThreshold = 1.5;

        /// How many consecutive near-identical comparisons before the
        /// student is flagged. Two comparisons means three captures,
        /// which at a five-minute interval is a quarter of an hour of
        /// not moving.
        private const int StaticStreakForFlag = 2;

        /// Edge of the square greyscale thumbnail compared between
        /// captures.
        private const int SignatureSize = 32;

        private void Overlay_SegmentStarted(object sender, EventArgs e)
        {
            if (_segmentRunning || _segmentTimer == null) return;
            _segmentRunning = true;
            _segmentId++;
            _segmentStartedAt = DateTime.Now;
            // Comparisons only mean something within one continuous span
            // of sampling; across a gap between slides they would be
            // comparing pictures taken minutes apart for no reason.
            _signatures.Clear();
            _staticStreak.Clear();

            int minutes = _appSettings != null ? _appSettings.CaptureIntervalMinutes : 5;
            if (minutes < 1) minutes = 1;      // a hand-edited 0 would spin the pipeline continuously
            if (minutes > 60) minutes = 60;
            _segmentTimer.Interval = minutes * 60 * 1000;

            TerminalLog($"Segment {_segmentId} started - sampling every {minutes} minute(s).");
            SetStatus(T($"Segment {_segmentId} running.", $"Segmen {_segmentId} berjalan."));

            // Sample straight away rather than making the teacher wait out
            // the first interval: it confirms the thing is working, and it
            // means even a two-minute slide produces one observation.
            RunSegmentCapture();
        }

        private void Overlay_SegmentEnded(object sender, EventArgs e)
        {
            StopSegment(true);
        }

        /// Ends a running segment. evaluate is false when the segment is
        /// being torn down rather than finished by the teacher - a Zoom
        /// drop, or the overlay closing - where a summary would be
        /// reporting on a span that was cut off rather than completed.
        private void StopSegment(bool evaluate)
        {
            if (!_segmentRunning) return;
            _segmentRunning = false;
            _segmentTimer?.Stop();
            if (_overlay != null && !_overlay.IsDisposed) _overlay.SetRunning(false);
            if (evaluate) EvaluateSegment(_segmentId);
            else TerminalLog($"Segment {_segmentId} interrupted - captures kept, no summary.");
        }

        /// One capture inside a running segment.
        ///
        /// The interval is measured from the END of a capture, not its
        /// start: the timer is stopped while the pipeline works and
        /// re-armed once it finishes. A slow Gemini call therefore pushes
        /// the next sample back instead of landing on top of it, and the
        /// spacing stays even when the network does not.
        private void RunSegmentCapture()
        {
            _segmentTimer.Stop();
            BeginCaptureCycle(true, success =>
            {
                if (_overlay != null && !_overlay.IsDisposed) _overlay.NotifyCycleComplete(success);
                if (!_segmentRunning) return;
                if (_overlay != null && !_overlay.IsDisposed) _overlay.SetNextCapture(_segmentTimer.Interval);
                _segmentTimer.Start();
            });
        }

        /// Capture -> vision -> classify, once. onComplete always fires,
        /// on the UI thread, exactly once.
        private void BeginCaptureCycle(bool auto, Action<bool> onComplete)
        {
            if (_captureInFlight)
            {
                TerminalLog("Skipped a capture - the previous one is still running.");
                onComplete(false);
                return;
            }
            _captureInFlight = true;
            _autoMode = auto;
            if (_overlay != null && !_overlay.IsDisposed) _overlay.SetBusy(true);

            Action<bool> finish = success =>
            {
                _captureInFlight = false;
                _autoMode = false;
                if (_overlay != null && !_overlay.IsDisposed) _overlay.SetBusy(false);
                onComplete(success);
            };

            // Zoom's own window has to be moved and briefly flashed
            // on-screen for the grab to work at all, and that is
            // UI-thread-only work - it cannot move off with the rest.
            // Stale paths from the previous capture would otherwise be
            // attributed to this one if vision failed in between.
            _lastCropPaths = new List<string>();

            int saved = CapturePerStudent();

            // Nobody had a camera on. That is a real observation about the
            // room, not a failed capture, so it is recorded as one rather
            // than dropped - and there is nothing to send to Gemini.
            if (saved == 0)
            {
                if (_offCamUids.Count > 0)
                {
                    RecordSlide(new Dictionary<string, int> { { OffCamLabel, _offCamUids.Count } },
                                OffCamObservations());
                    TerminalLog($"No cameras on - recorded {_offCamUids.Count} off camera, nothing to classify.");
                    finish(true);
                }
                else
                {
                    finish(false);
                }
                return;
            }

            DoRunVisionAsync(ok =>
            {
                if (!ok) { finish(false); return; }
                DoClassify(finish);
            });
        }

        /// Summarises one segment from the captures taken inside it.
        private void EvaluateSegment(int segmentId)
        {
            var slides = _slides.Where(x => x.SegmentId == segmentId).ToList();
            int minutes = (int)Math.Round((DateTime.Now - _segmentStartedAt).TotalMinutes);

            if (slides.Count == 0)
            {
                TerminalLog($"Segment {segmentId} ended with no successful captures - nothing to evaluate.");
                SetStatus(T("Segment ended - no captures.", "Segmen selesai - tidak ada tangkapan."));
                return;
            }

            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var slide in slides)
            {
                if (slide.Counts == null) continue;
                foreach (var kv in slide.Counts)
                {
                    int existing;
                    totals[kv.Key] = totals.TryGetValue(kv.Key, out existing) ? existing + kv.Value : kv.Value;
                }
            }

            var parts = new List<string>();
            foreach (var kv in totals) parts.Add($"{kv.Key}={kv.Value}");
            TerminalLog($"Segment {segmentId}: {slides.Count} capture(s) over ~{minutes}m - " +
                        string.Join(", ", parts));

            if (slides.Count < MinSamplesForPercentage)
            {
                TerminalLog($"Too few samples for a percentage (minimum {MinSamplesForPercentage}) - reporting raw labels only.");
                SetStatus(T($"Segment {segmentId}: 1 sample only - too few for a percentage.",
                            $"Segmen {segmentId}: baru 1 sampel - terlalu sedikit untuk persentase."));
                return;
            }

            int focused, counted = 0;
            totals.TryGetValue(FocusLabel, out focused);
            foreach (var kv in totals)
            {
                if (NotCountedTowardFocus.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) continue;
                counted += kv.Value;
            }

            if (counted <= 0)
            {
                SetStatus(T($"Segment {segmentId}: nothing countable.", $"Segmen {segmentId}: tidak ada yang bisa dihitung."));
                return;
            }

            int pct = (int)Math.Round(focused * 100.0 / counted);
            TerminalLog($"Segment {segmentId} focus share: {pct}% ({focused}/{counted} observations; " +
                        $"{string.Join(", ", NotCountedTowardFocus)} excluded) across {slides.Count} sample(s).");
            // Worded as a share of the moments sampled, not of the lecture.
            // The two are not the same thing and the difference is the
            // first question this number will be asked.
            SetStatus(T($"Segment {segmentId}: {pct}% focused across {slides.Count} samples.",
                        $"Segmen {segmentId}: {pct}% fokus dari {slides.Count} pengambilan."));
        }

        private void Overlay_RestoreRequested(object sender, EventArgs e)
        {
            _overlay?.Hide();
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Maximized;

            // Zoom holds the foreground while we're capturing, and Windows
            // won't hand it back on Activate() alone - the window comes up
            // behind Zoom. A brief TopMost flip is the reliable way past
            // the foreground lock without leaving the app pinned on top.
            bool wasTopMost = TopMost;
            TopMost = true;
            TopMost = wasTopMost;

            Activate();
            BringToFront();
        }

        private void RecordSlide(Dictionary<string, int> counts, List<StudentObservation> students = null)
        {
            var record = new SlideRecord
            {
                Id = _slides.Count + 1,
                CapturedAt = DateTime.Now,
                Counts = counts,
                SegmentId = _segmentId,
                Students = students ?? new List<StudentObservation>(),
            };
            _slides.Add(record);
            _dashboard.AddSlide(record);
        }

        // --- Per-student attribution and presence ------------------------

        /// Turns one capture into one row per student.
        ///
        /// attentio_vision pushes crop_paths in the same loop that builds
        /// the composite, so crop_paths[i] is grid tile i+1; gemini.rs
        /// labels tiles in that same reading order and reports
        /// tile_index. Joining the two on the index recovers which label
        /// belongs to which student, which is information the pipeline
        /// was already producing and C# was discarding.
        private List<StudentObservation> BuildObservations(List<Dictionary<string, object>> tiles)
        {
            var byUid = new Dictionary<uint, StudentObservation>();
            var confidence = new Dictionary<uint, double>();

            // tile_index (1-based) -> label, from the classifier.
            var labels = new Dictionary<int, string>();
            var scores = new Dictionary<int, double>();
            if (tiles != null)
            {
                foreach (var tile in tiles)
                {
                    int? index = GetJsonInt(tile, "tile_index");
                    if (index == null) continue;
                    labels[index.Value] = GetJsonString(tile, "label_name") ?? "";
                    scores[index.Value] = GetJsonDouble(tile, "confidence");
                }
            }

            for (int i = 0; i < _lastCropPaths.Count; i++)
            {
                uint uid;
                if (!TryUidFromCropPath(_lastCropPaths[i], out uid)) continue;

                string label;
                labels.TryGetValue(i + 1, out label);
                double conf;
                scores.TryGetValue(i + 1, out conf);

                // Normally one face per pinned screenshot, but a lingering
                // self-view picture-in-picture can give one student two
                // tiles. Keep whichever the classifier was surer of
                // rather than whichever happened to come second.
                StudentObservation existing;
                if (byUid.TryGetValue(uid, out existing) && confidence[uid] >= conf) continue;

                double motion = UpdateSignature(uid, _lastCropPaths[i]);
                int streak;
                _staticStreak.TryGetValue(uid, out streak);

                byUid[uid] = new StudentObservation
                {
                    Uid = uid,
                    Name = DisplayNameFor(uid),
                    Label = label ?? "",
                    MotionScore = motion,
                    StaticStreak = streak,
                    SuspectedStatic = streak >= StaticStreakForFlag,
                };
                confidence[uid] = conf;
            }

            var observations = new List<StudentObservation>(byUid.Values);
            observations.AddRange(OffCamObservations());

            // Captured, camera on, but the detector accepted no face from
            // their tile - a different situation from a camera that was
            // off, and worth keeping apart on the teacher's screen.
            foreach (var pair in _captureNames)
            {
                if (byUid.ContainsKey(pair.Key)) continue;
                if (_offCamUids.Contains(pair.Key)) continue;
                observations.Add(new StudentObservation
                {
                    Uid = pair.Key,
                    Name = pair.Value,
                    NoFaceFound = true,
                });
            }

            var flagged = observations.Where(o => o.SuspectedStatic).ToList();
            if (flagged.Count > 0)
            {
                TerminalLog("Suspected static image (camera on, picture not changing): " +
                            string.Join(", ", flagged.Select(o => $"{o.Name} [{o.MotionScore:0.00}]")));
            }
            return observations;
        }

        private List<StudentObservation> OffCamObservations()
        {
            var list = new List<StudentObservation>();
            foreach (uint uid in _offCamUids)
            {
                list.Add(new StudentObservation
                {
                    Uid = uid,
                    Name = DisplayNameFor(uid),
                    CameraOff = true,
                });
            }
            return list;
        }

        /// student_{uid}_face{n}.png, written by attentio_vision from the
        /// capture filename's stem.
        private static bool TryUidFromCropPath(string path, out uint uid)
        {
            uid = 0;
            if (string.IsNullOrEmpty(path)) return false;
            string stem = Path.GetFileNameWithoutExtension(path) ?? "";
            string[] parts = stem.Split('_');
            return parts.Length >= 2 && uint.TryParse(parts[1], out uid);
        }

        /// Compares this capture's crop against the last one for the same
        /// student and remembers the new one. Returns the mean absolute
        /// difference, or -1 when there was nothing to compare against.
        private double UpdateSignature(uint uid, string cropPath)
        {
            byte[] now = ComputeSignature(cropPath);
            if (now == null) return -1;

            byte[] before;
            double difference = _signatures.TryGetValue(uid, out before)
                ? SignatureDifference(before, now)
                : -1;
            _signatures[uid] = now;

            if (difference < 0)
            {
                _staticStreak[uid] = 0;
            }
            else if (difference < StaticPixelThreshold)
            {
                int streak;
                _staticStreak.TryGetValue(uid, out streak);
                _staticStreak[uid] = streak + 1;
            }
            else
            {
                _staticStreak[uid] = 0;
            }
            return difference;
        }

        /// A small greyscale thumbnail of a face crop.
        ///
        /// Read through a stream rather than Image.FromFile, which holds
        /// the file open for the lifetime of the Image and would block
        /// the capture purge later.
        private static byte[] ComputeSignature(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                using (var stream = File.OpenRead(path))
                using (var source = Image.FromStream(stream))
                using (var small = new Bitmap(SignatureSize, SignatureSize))
                {
                    using (var g = Graphics.FromImage(small))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.DrawImage(source, 0, 0, SignatureSize, SignatureSize);
                    }

                    var bytes = new byte[SignatureSize * SignatureSize];
                    int at = 0;
                    for (int y = 0; y < SignatureSize; y++)
                    {
                        for (int x = 0; x < SignatureSize; x++)
                        {
                            Color c = small.GetPixel(x, y);
                            bytes[at++] = (byte)((c.R * 299 + c.G * 587 + c.B * 114) / 1000);
                        }
                    }
                    return bytes;
                }
            }
            catch
            {
                return null;   // an unreadable crop is not worth failing a capture over
            }
        }

        private static double SignatureDifference(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return -1;
            long sum = 0;
            for (int i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
            return (double)sum / a.Length;
        }

        /// Re-applies the current palette/language to the controls BuildUi()
        /// already built, in place. Deliberately NOT a BuildUi() rebuild -
        /// that would also wipe the live auth/status state MainForm_Load and
        /// the SDK's own callbacks set (status text, btnJoin.Enabled), which
        /// nothing here can safely re-derive.
        private void ApplyPaletteAndLanguage(bool paletteChanged, bool languageChanged)
        {
            BackColor = PageBg;

            if (paletteChanged)
            {
                // Colours, across every screen at once. Most of this UI is
                // owner-drawn and reads Theme at paint time, so Restyle
                // only has to fix the colours WinForms stored as properties
                // when the controls were built - and then repaint.
                Theme.Restyle(this);
                if (_overlay != null && !_overlay.IsDisposed) Theme.Restyle(_overlay);
            }

            if (languageChanged)
            {
                // Each panel owns the strings it cannot redraw from
                // scratch; the log rebuilds its rows outright.
                if (_sidebar != null) _sidebar.ApplyLanguage();
                if (_dashboard != null) _dashboard.ApplyLanguage();
                if (_logPanel != null) _logPanel.Reload();
            }

            // Settings is rebuilt for either change rather than retexted.
            // Its copy is localized inline across six cards, and a rebuild
            // reads every colour fresh - which matters most here, because
            // Settings is the screen the teacher is looking at when they
            // flip the switch. Deferred, because the Save button that got
            // us here is one of the controls about to be disposed, and
            // disposing it mid-click crashes the handler.
            if (_settingsPanel != null && IsHandleCreated)
                BeginInvoke(new Action(RebuildSettingsPanel));

            lblTitle.ForeColor = InkNavy;
            _lblJoinHeading.ForeColor = InkNavy;
            _lblJoinHeading.Text = T("Join the meeting", "Gabung ke rapat");
            lblSubtitle.ForeColor = MutedGray;
            lblSubtitle.Text = T("Attentio will sit in quietly and start monitoring once connected.", "Attentio akan ikut diam-diam dan mulai memantau begitu terhubung.");

            pnlTopRule.BackColor = DividerColor;

            lblMeetingLabel.ForeColor = MutedGray;
            lblMeetingLabel.Text = T("Meeting ID", "ID Rapat");
            lblPasscodeLabel.ForeColor = MutedGray;
            lblPasscodeLabel.Text = T("Passcode", "Kode Sandi");

            pnlMeetingId.BackColor = InputBg;
            pnlMeetingId.BorderColorNormal = CardBorder;
            pnlMeetingId.BorderColorFocused = BrandBlue;
            txtMeetingId.BackColor = InputBg;
            txtMeetingId.ValueColor = InkNavy;
            txtMeetingId.RefreshColors();
            pnlMeetingId.Invalidate();

            pnlPasscode.BackColor = InputBg;
            pnlPasscode.BorderColorNormal = CardBorder;
            pnlPasscode.BorderColorFocused = BrandBlue;
            txtPasscode.BackColor = InputBg;
            txtPasscode.ValueColor = InkNavy;
            txtPasscode.RefreshColors();
            pnlPasscode.Invalidate();

            btnJoin.Text = T("Join & start monitoring", "Gabung & mulai pantau");
            StylePrimaryButton(btnJoin);

            lblStatus.ForeColor = MutedGray;

            lnkSettings.Text = T("Settings", "Pengaturan");
            lnkSettings.LinkColor = MutedGray;
            lnkSettings.ActiveLinkColor = InkNavy;
            lnkSettings.VisitedLinkColor = MutedGray;

            // The status pill keeps its four colours in fields rather than
            // reading Theme at paint time, and this is what re-derives
            // them. Cheap - it only counts attached displays.
            UpdateVirtualDisplayPill();

            Refresh();
        }

        private void RebuildSettingsPanel()
        {
            if (_settingsPanel == null || _settingsPanel.IsDisposed) return;
            try { _settingsPanel.Rebuild(); }
            catch (ObjectDisposedException) { /* screen went away mid-rebuild */ }
        }

        private void MainForm_Load(object sender, EventArgs e)
        {
            // Anything left behind by a run that did not close cleanly.
            PurgeCaptureFolders();

            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            UpdateVirtualDisplayPill();
            StartVirtualDisplayIfManaged();

            var settings = Settings.Load(out string settingsError);
            if (settings == null)
            {
                // First run on this machine, or someone deleted the file.
                // Walk the teacher through it rather than leaving them on
                // a disabled Join button with a sentence about a .env file
                // they have never heard of.
                if (FirstRunForm.RunSetup(this))
                {
                    settings = Settings.Load(out settingsError);
                }
            }
            if (settings == null)
            {
                SetStatus("Setup needed: " + settingsError);
                btnJoin.Enabled = false;
                ShowJoinScreen();
                return;
            }

            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            var initParam = new InitParam
            {
                sdk_dll_path = exeDir,
                web_domain = "https://zoom.us",
                support_url = "https://zoom.us",
                language_id = SDK_LANGUAGE_ID.LANGUAGE_English,
                enable_log = true,
                enableFips = false,
            };

            SDKError err = CZoomSDKeDotNetWrap.Instance.Initialize(initParam);
            // Initialize() sets a process-wide app ID of the SDK's own,
            // which is what dragged this window under Zoom's taskbar
            // button. Put ours back now that it has run.
            TaskbarIdentity.ApplyToProcess();
            TaskbarIdentity.Apply(this);
            if (err != SDKError.SDKERR_SUCCESS)
            {
                SetStatus("SDK init failed: " + err);
                btnJoin.Enabled = false;
                ShowJoinScreen();
                return;
            }

            authService = CZoomSDKeDotNetWrap.Instance.GetAuthServiceWrap();
            meetingService = CZoomSDKeDotNetWrap.Instance.GetMeetingServiceWrap();
            authService.Add_CB_onAuthenticationReturn(OnAuthenticationReturn);
            meetingService.Add_CB_onMeetingStatusChanged(OnMeetingStatusChanged);

            string jwt = JwtGenerator.Generate(settings.SdkKey, settings.SdkSecret);
            SetStatus(T("Authenticating with Zoom...", "Mengautentikasi ke Zoom..."));
            btnJoin.Enabled = false;

            var authContext = new AuthContext { jwt_token = jwt };
            err = authService.SDKAuth(authContext);
            if (err != SDKError.SDKERR_SUCCESS)
            {
                SetStatus("SDKAuth() call failed: " + err);
                ShowJoinScreen();
            }
        }

        private void OnAuthenticationReturn(AuthResult ret)
        {
            if (ret != AuthResult.AUTHRET_SUCCESS)
            {
                SetStatus("Zoom authentication failed (" + ret + "). Check ZOOM_SDK_KEY/SECRET in zoom_app.env.");
                ShowJoinScreen();
                return;
            }
            authenticated = true;
            SetStatus(T("Ready. Enter the meeting ID and passcode, then click Join.",
                        "Siap. Masukkan ID rapat dan kode sandi, lalu klik Gabung."));
            // The design's landing screen once the app is actually up.
            ShowLogScreen();
            if (InvokeRequired) { Invoke(new Action(() => btnJoin.Enabled = true)); }
            else { btnJoin.Enabled = true; }
        }

        private void BtnJoin_Click(object sender, EventArgs e)
        {
            if (!authenticated)
            {
                SetStatus(T("Not authenticated yet - please wait.", "Belum terautentikasi - mohon tunggu."));
                return;
            }

            // .Value, not .Text - .Text would hand back the gray "123 4567
            // 8901" placeholder when the box is empty.
            string meetingIdText = txtMeetingId.Value.Trim().Replace(" ", "").Replace("-", "");
            if (!ulong.TryParse(meetingIdText, out ulong meetingNumber))
            {
                SetStatus(T("Meeting ID should be numbers only (e.g. 123 456 7890 without spaces).",
                            "ID rapat harus angka saja (misal 123 456 7890 tanpa spasi)."));
                return;
            }
            _currentMeetingId = txtMeetingId.Value.Trim();

            var withoutLogin = new JoinParam4WithoutLogin
            {
                meetingNumber = meetingNumber,
                userName = "Attentio",
                psw = txtPasscode.Value.Trim(),
                vanityID = "",
                userZAK = "",
                customer_key = "",
                webinarToken = "",
                isVideoOff = false,
                isAudioOff = false,
                isDirectShareDesktop = false,
            };

            var joinParam = new JoinParam
            {
                userType = SDKUserType.SDK_UT_WITHOUT_LOGIN,
                withoutloginJoin = withoutLogin,
            };

            SetStatus(T("Joining meeting...", "Menggabung ke rapat..."));
            btnJoin.Enabled = false;

            SDKError err = meetingService.Join(joinParam);
            if (err != SDKError.SDKERR_SUCCESS)
            {
                SetStatus("Join call failed: " + err);
                btnJoin.Enabled = true;
            }
        }

        private void BtnLeave_Click(object sender, EventArgs e)
        {
            // Read by the teardown below, and cleared on the next join.
            _leavingDeliberately = true;

            // This used to be a bare meetingService.Leave() with no null
            // check, no look at the returned SDKError and no try/catch, so
            // anything the SDK didn't like surfaced as a crash dialog - or
            // worse, silently did nothing and left the dashboard stuck in
            // a meeting that had already gone.
            if (meetingService == null)
            {
                SetStatus(T("Not in a meeting.", "Tidak sedang dalam rapat."));
                SetJoinedUi(false);
                return;
            }

            try
            {
                SDKError err = meetingService.Leave(LeaveMeetingCmd.LEAVE_MEETING);
                if (err == SDKError.SDKERR_SUCCESS) return;

                // Most often SDKERR_WRONG_USAGE: the SDK no longer thinks
                // it's in a meeting (the host already ended it, or the
                // connection dropped). Nothing to leave, so just take the
                // UI back out of the meeting state itself.
                TerminalLog("Leave returned " + err + " - ending the session locally.");
                SetStatus("Left the meeting (" + err + ").");
                SetJoinedUi(false);
            }
            catch (Exception ex)
            {
                TerminalLog("Leave threw: " + ex);
                SetStatus("Couldn't leave cleanly: " + ex.Message);
                SetJoinedUi(false);
            }
        }

        /// The display to park the Zoom window on while capturing: any
        /// attached screen that is not the one the teacher is working on.
        /// With the Virtual Display Driver enabled that is the virtual
        /// display; a real second monitor or a dummy plug works the same
        /// way. Null when the primary monitor is all there is, in which
        /// case the caller falls back to flashing it on the primary.
        ///
        /// Deliberately "not primary" rather than a lookup against the
        /// instance ID saved in Settings: Windows exposes no direct mapping
        /// from a PnP device ID to a Screen, and anything that is not the
        /// teacher's own monitor is somewhere they will not see it.
        private static Screen FindOffstageScreen()
        {
            try
            {
                foreach (Screen screen in Screen.AllScreens)
                {
                    if (!screen.Primary) return screen;
                }
            }
            catch { /* enumeration can fail mid display-change */ }
            return null;
        }

        /// Zoom is parked on this display and screenshotted there, so its
        /// size decides how many pixels each student's face is made of.
        /// A virtual display left at 800x600 squeezes the Zoom window,
        /// which shrinks every tile and hands the detector a worse image
        /// than it needs to do its job.
        ///
        /// A no-op when the display is already this size, which is the
        /// normal case after the first capture. Never touches the primary
        /// monitor - FindOffstageScreen only ever returns a secondary.
        private const int OffstageWidth = 1920;
        private const int OffstageHeight = 1080;

        private Screen EnsureOffstageResolution(Screen offstage)
        {
            if (offstage == null || offstage.Primary) return offstage;
            if (offstage.Bounds.Width >= OffstageWidth && offstage.Bounds.Height >= OffstageHeight) return offstage;

            string name = offstage.DeviceName;
            string error;
            if (!VirtualDisplay.TrySetResolution(name, OffstageWidth, OffstageHeight, out error))
            {
                TerminalLog($"Capture: couldn't set {name} to {OffstageWidth}x{OffstageHeight} - {error} " +
                            "Carrying on at its current size.");
                return offstage;
            }

            TerminalLog($"Capture: set {name} to {OffstageWidth}x{OffstageHeight}.");
            // Screen objects cache their bounds, so the old one still
            // reports the pre-change size - look it up again.
            foreach (Screen screen in Screen.AllScreens)
            {
                if (screen.DeviceName == name) return screen;
            }
            return offstage;
        }

        private void HideMeetingWindow()
        {
            try
            {
                IMeetingUIControllerDotNetWrap uiCtrl = meetingService.GetUIController();
                if (uiCtrl == null) return;

                // The C++/CLI header declares these as tracking-handle
                // references ("HWNDDotNet^%"), which the compiled metadata
                // exposes to C# as "ref System.ValueType" rather than
                // "ref HWNDDotNet" directly - box/unbox through ValueType.
                ValueType hFirstBoxed = default(HWNDDotNet);
                ValueType hSecondBoxed = default(HWNDDotNet);
                SDKError err = uiCtrl.GetMeetingUIWnd(ref hFirstBoxed, ref hSecondBoxed);
                if (err != SDKError.SDKERR_SUCCESS) return;

                HWNDDotNet hFirst = (HWNDDotNet)hFirstBoxed;
                HWNDDotNet hSecond = (HWNDDotNet)hSecondBoxed;

                uint flags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
                if (hFirst.value != 0)
                    SetWindowPos(new IntPtr(hFirst.value), IntPtr.Zero, OFFSCREEN_X, OFFSCREEN_Y, 0, 0, flags);
                if (hSecond.value != 0)
                    SetWindowPos(new IntPtr(hSecond.value), IntPtr.Zero, OFFSCREEN_X, OFFSCREEN_Y, 0, 0, flags);
            }
            catch (Exception ex)
            {
                // Non-fatal - the bot still works, the window is just visible.
                SetStatus("In the meeting (couldn't relocate Zoom window off-screen: " + ex.Message + ")");
            }
        }

        // ------------------------------------------------------------------
        // Gallery-page capture. Step 1 of the vision pipeline: force Gallery
        // View, screenshot each page individually (NOT one shrunk combined
        // image - resolution matters for Gemini confidence later), save the
        // raw pages to disk. YOLO/crop/composite happens in the Rust side
        // next, reading these files.
        // ------------------------------------------------------------------

        /// The Run Vision step on its own, driven by the capture
        /// overlay's Capture->RunVision->Classify cycle
        /// (CaptureOverlayForm). Returns whether a usable composite grid
        /// came out the other end.
        /// Reports a pipeline problem. Unattended, a modal dialog is the
        /// wrong answer - it would block every capture behind it and sit
        /// on the teacher's screen during the lecture - so in auto mode
        /// this goes to the status line and the terminal log instead.
        private void ReportProblem(string text, string caption)
        {
            TerminalLog(caption + ": " + text);
            if (_autoMode)
            {
                SetStatus(caption + " - see terminal log.");
                return;
            }
            MessageBox.Show(text, caption, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        /// The vision stage, off the UI thread.
        ///
        /// RustInterop.RunPipeline is a synchronous native call that runs
        /// YOLO over every captured tile - seconds of work. Run from a
        /// timer tick on the UI thread it froze the overlay solid for the
        /// duration of every capture, which at one manual capture nobody
        /// noticed and at eighteen automatic ones per lecture is the first
        /// thing anyone sees. Only the native call moves: the checks
        /// before it and the parsing after it stay on the UI thread, so
        /// the _last* fields are still only ever touched from one thread.
        private void DoRunVisionAsync(Action<bool> onComplete)
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string capturesDir = Path.Combine(exeDir, "captures");
            string modelPath = Path.Combine(exeDir, "models", "best_yolov8m_face_expr_resplit.onnx");
            string outputDir = Path.Combine(exeDir, "captures", "vision_output");

            if (!Directory.Exists(capturesDir) || Directory.GetFiles(capturesDir, "student_*.png").Length == 0)
            {
                ReportProblem("No captured students found. Click Capture first (while in a meeting).", "Run Vision");
                onComplete(false);
                return;
            }
            if (!File.Exists(modelPath))
            {
                ReportProblem(
                    $"Model file not found:\n{modelPath}\n\nCopy best_yolov8m_face_expr_resplit.onnx into the 'models' folder next to Attentio.exe.",
                    "Run Vision");
                onComplete(false);
                return;
            }

            SetStatus("Running YOLO + composite...");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string json = null;
                string failure = null;
                try { json = RustInterop.RunPipeline(capturesDir, modelPath, outputDir); }
                catch (Exception ex) { failure = ex.ToString(); }

                Action finish = () =>
                {
                    if (failure != null)
                    {
                        ReportProblem(failure, "Run Vision failed");
                        onComplete(false);
                        return;
                    }
                    SetStatus("Vision pipeline finished.");
                    TerminalLog("Run Vision result: " + json);
                    onComplete(ApplyVisionResult(json));
                };
                if (InvokeRequired) Invoke(finish); else finish();
            });
        }

        /// Parses what the Rust pipeline returned and records the composite
        /// grid it produced. UI thread only.
        private bool ApplyVisionResult(string json)
        {
            var dict = ParseJsonObject(json);
            if (dict == null || dict.ContainsKey("error")) return false;

            string compositePath = GetJsonString(dict, "composite_path");
            if (string.IsNullOrEmpty(compositePath)) return false;

            _lastCompositePath = compositePath;
            _lastCropPaths = GetJsonStringList(dict, "crop_paths");
            _lastNumTiles = GetJsonInt(dict, "faces_accepted") ?? 0;
            _lastGridCols = (uint)(GetJsonInt(dict, "grid_cols") ?? 0);
            _lastGridRows = (uint)(GetJsonInt(dict, "grid_rows") ?? 0);
            _lastTileW = (uint)(GetJsonInt(dict, "tile_w") ?? 0);
            _lastTileH = (uint)(GetJsonInt(dict, "tile_h") ?? 0);
            return _lastNumTiles > 0;
        }

        /// The Classify step on its own, driven by the same overlay
        /// cycle as DoRunVision above. Classify is a real network call (Gemini), so this stays
        /// asynchronous: onComplete (optional) fires back on the UI thread
        /// once the whole thing - including the new SlideRecord going into
        /// the dashboard - is done, with whether it succeeded.
        private void DoClassify(Action<bool> onComplete)
        {
            if (string.IsNullOrEmpty(_lastCompositePath) || _lastNumTiles <= 0)
            {
                ReportProblem("No composite grid available. Click Run Vision first.", "Classify");
                onComplete?.Invoke(false);
                return;
            }

            string apiKey = Settings.LoadGeminiApiKey(out string keyError);
            if (string.IsNullOrEmpty(apiKey))
            {
                ReportProblem(keyError, "Classify");
                onComplete?.Invoke(false);
                return;
            }

            TerminalLog($"Classify clicked - {_lastNumTiles} tile(s), grid {_lastGridRows}x{_lastGridCols}.");
            SetStatus("Sending composite grid to Gemini...");

            // Off the UI thread - a real HTTP call (with retries/fallback
            // models) can take several seconds, and this is invoked
            // directly from Rust, not through SetStatus/TerminalLog's own
            // InvokeRequired marshaling until each log line is appended.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string json;
                try
                {
                    json = RustInterop.ClassifyComposite(
                        _lastCompositePath,
                        _lastNumTiles,
                        _lastGridCols,
                        _lastGridRows,
                        _lastTileW,
                        _lastTileH,
                        apiKey,
                        _appSettings.GeminiModel);
                }
                catch (Exception ex)
                {
                    json = null;
                    TerminalLog("ERROR calling Rust: " + ex.Message);
                }

                bool success = false;
                Dictionary<string, int> slideCounts = null;
                List<Dictionary<string, object>> tiles = null;

                if (json != null)
                {
                    var dict = ParseJsonObject(json);
                    var log = GetJsonStringList(dict, "log");
                    foreach (string line in log)
                    {
                        TerminalLog(line);
                    }

                    if (dict != null && dict.ContainsKey("error") && log.Count == 0)
                    {
                        // The error string itself can contain an embedded
                        // "---log---" section (see gemini.rs) when every
                        // model/retry failed - show it raw if we didn't
                        // already get a structured log array above.
                        TerminalLog("ERROR: " + GetJsonString(dict, "error"));
                    }
                    else if (dict != null && !dict.ContainsKey("error"))
                    {
                        var counts = GetJsonObject(dict, "class_counts");
                        if (counts != null)
                        {
                            var parts = new List<string>();
                            slideCounts = new Dictionary<string, int>();
                            foreach (var kv in counts)
                            {
                                parts.Add($"{kv.Key}={kv.Value}");
                                int.TryParse(Convert.ToString(kv.Value), out int n);
                                slideCounts[kv.Key] = n;
                            }
                            // The off-camera students never reached Gemini
                            // - they were never screenshotted - so their
                            // tally is added here, on the one path where a
                            // slide actually gets recorded.
                            if (_offCamUids.Count > 0) slideCounts[OffCamLabel] = _offCamUids.Count;
                            tiles = GetJsonObjectList(dict, "classifications");
                            TerminalLog("Class counts: " + string.Join(", ", parts) +
                                        (_offCamUids.Count > 0 ? $", {OffCamLabel}={_offCamUids.Count}" : ""));
                            success = true;
                        }
                    }
                }

                if (_appSettings.NotificationSoundEnabled)
                {
                    try { System.Media.SystemSounds.Asterisk.Play(); } catch { /* audio device unavailable - never fail the pipeline over a sound */ }
                }

                if (InvokeRequired)
                {
                    Invoke(new Action(() =>
                    {
                        SetStatus("Classify finished - see terminal log.");
                        if (success && slideCounts != null)
                        {
                            RecordSlide(slideCounts, BuildObservations(tiles));
                        }
                        onComplete?.Invoke(success);
                    }));
                }
                else
                {
                    SetStatus("Classify finished - see terminal log.");
                    if (success && slideCounts != null)
                    {
                        RecordSlide(slideCounts, BuildObservations(tiles));
                    }
                    onComplete?.Invoke(success);
                }
            });
        }

        // --- Minimal JSON helpers -------------------------------------------
        // .NET Framework 4.8 ships JavaScriptSerializer (System.Web.Extensions)
        // out of the box, so this avoids pulling in a new NuGet dependency
        // (e.g. Newtonsoft.Json) just to read the handful of flat fields we
        // need out of Rust's JSON replies.

        private static Dictionary<string, object> ParseJsonObject(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var serializer = new JavaScriptSerializer();
                return serializer.Deserialize<Dictionary<string, object>>(json);
            }
            catch
            {
                return null;
            }
        }

        private static string GetJsonString(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            return dict[key].ToString();
        }

        private static double GetJsonDouble(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return 0;
            try { return Convert.ToDouble(dict[key], System.Globalization.CultureInfo.InvariantCulture); }
            catch { return 0; }
        }

        private static int? GetJsonInt(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            try { return Convert.ToInt32(dict[key]); } catch { return null; }
        }

        private static Dictionary<string, object> GetJsonObject(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return null;
            return dict[key] as Dictionary<string, object>;
        }

        private static List<Dictionary<string, object>> GetJsonObjectList(Dictionary<string, object> dict, string key)
        {
            var result = new List<Dictionary<string, object>>();
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return result;
            var enumerable = dict[key] as System.Collections.IEnumerable;
            if (enumerable == null) return result;
            foreach (object item in enumerable)
            {
                var row = item as Dictionary<string, object>;
                if (row != null) result.Add(row);
            }
            return result;
        }

        private static List<string> GetJsonStringList(Dictionary<string, object> dict, string key)
        {
            var result = new List<string>();
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return result;
            if (dict[key] is System.Collections.IEnumerable enumerable)
            {
                foreach (var item in enumerable)
                {
                    if (item != null) result.Add(item.ToString());
                }
            }
            return result;
        }

        private bool TryGetWallViewPageInfo(IMeetingUIControllerDotNetWrap uiCtrl, out int currentPage, out int totalPages)
        {
            currentPage = 0;
            totalPages = 0;

            // Same C++/CLI box/unbox quirk as GetMeetingUIWnd: a "Type^%"
            // value-class reference parameter compiles to "ref System.ValueType".
            ValueType infoBoxed = default(VideoWallPageInfoParam);
            SDKError err = uiCtrl.GetWallViewPageInfo(ref infoBoxed);
            if (err != SDKError.SDKERR_SUCCESS) return false;

            VideoWallPageInfoParam info = (VideoWallPageInfoParam)infoBoxed;
            currentPage = info.nCurrentPage;
            totalPages = info.nTotalPages;
            return true;
        }

        private Bitmap CaptureWindowToBitmap(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out RECT rect)) return null;
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) return null;

            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                // PrintWindow (even with PW_RENDERFULLCONTENT) came back
                // solid white for the pinned video tile specifically, even
                // though the surrounding chrome (toolbar, participant count)
                // captured fine - the single pinned-video render area is
                // almost certainly its own GPU-composited child surface that
                // PrintWindow doesn't walk correctly, distinct from the
                // whole-window occlusion issue we already fixed. Grabbing
                // directly off the physical screen sidesteps that entirely:
                // it captures whatever is actually displayed on-screen, and
                // we already force this window to be the genuine, unoccluded
                // foreground window right before calling this (see
                // SetForegroundWindow/BringWindowToTop above), so the real
                // pixels are guaranteed to be there.
                g.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(width, height));
            }
            return bmp;
        }

        private static string SanitizeFileNamePart(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars())
                s = s.Replace(c, '_');
            return s;
        }

        /// Pins each non-excluded participant to the first view one at a
        /// time and screenshots that single-person view - gives one
        /// max-resolution shot per student directly, using the SDK's own
        /// participant metadata (IsHost/IsMySelf) to exclude the teacher and
        /// the bot itself. Replaces the earlier full-gallery-page approach,
        /// which also sidesteps the still-unresolved SwitchToVideoWall
        /// SDKERR_WRONG_USAGE issue entirely - pinning doesn't need it.
        /// Screenshots every student whose camera is on, and records
        /// the rest as off camera. Returns how many screenshots it saved.
        private int CapturePerStudent()
        {
            try
            {
                IMeetingParticipantsControllerDotNetWrap partCtrl = meetingService.GetMeetingParticipantsController();
                IMeetingVideoControllerDotNetWrap videoCtrl = meetingService.GetMeetingVideoController();
                IMeetingUIControllerDotNetWrap uiCtrl = meetingService.GetUIController();
                if (partCtrl == null || videoCtrl == null || uiCtrl == null)
                {
                    SetStatus("No meeting controllers - are you in a meeting?");
                    return 0;
                }

                ValueType hFirstBoxed = default(HWNDDotNet);
                ValueType hSecondBoxed = default(HWNDDotNet);
                SDKError err = uiCtrl.GetMeetingUIWnd(ref hFirstBoxed, ref hSecondBoxed);
                if (err != SDKError.SDKERR_SUCCESS)
                {
                    SetStatus("Couldn't get meeting window handle: " + err);
                    return 0;
                }
                HWNDDotNet hFirst = (HWNDDotNet)hFirstBoxed;
                if (hFirst.value == 0)
                {
                    SetStatus("Meeting window handle is empty.");
                    return 0;
                }
                IntPtr hwnd = new IntPtr(hFirst.value);

                // --- test-mode positioning (see constants above) -----------
                string testMode = Environment.GetEnvironmentVariable("ATTENTIO_CAPTURE_TEST");
                if (string.IsNullOrEmpty(testMode)) testMode = Settings.GetCaptureTestMode();
                TerminalLog($"DEBUG: testMode resolved to '{testMode}'.");
                int targetX = ONSCREEN_X, targetY = ONSCREEN_Y;
                bool stealFocus = true;
                string captureDirName = "captures";

                if (testMode == "1")
                {
                    stealFocus = false;
                    captureDirName = "captures_test1";
                    TerminalLog("TEST 1: primary monitor, no SetForegroundWindow (topmost only).");
                }
                else if (testMode == "2")
                {
                    stealFocus = false;
                    captureDirName = "captures_test2";
                    Screen[] screens = Screen.AllScreens;
                    if (screens.Length > 1)
                    {
                        Rectangle b = screens[1].Bounds;
                        targetX = b.X;
                        targetY = b.Y;
                        TerminalLog($"TEST 2: second monitor detected at ({targetX},{targetY}), no focus steal.");
                    }
                    else
                    {
                        TerminalLog("TEST 2: no second monitor attached - falling back to primary monitor position (result won't prove anything about a virtual display, just repeats Test 1).");
                    }
                }
                else
                {
                    // Normal runs: park Zoom offstage rather than at (0,0).
                    Screen offstage = FindOffstageScreen();
                    if (offstage != null)
                    {
                        offstage = EnsureOffstageResolution(offstage);
                        targetX = offstage.Bounds.X;
                        targetY = offstage.Bounds.Y;
                        TerminalLog($"Capture: parking Zoom on the offstage display at ({targetX},{targetY}) " +
                                    $"[{offstage.Bounds.Width}x{offstage.Bounds.Height}].");
                    }
                    else
                    {
                        TerminalLog("Capture: no second display attached, so Zoom has to flash on the primary monitor. Turn the virtual display on in Settings to keep it off-screen.");
                    }
                }

                // Brief flash to a real on-screen position is required -
                // Zoom's GPU swap-chain rendering pauses while the window is
                // hidden, off-screen, or merely occluded (confirmed: all
                // three produced solid-black/white captures). Whether true
                // OS foreground focus is ALSO required is exactly what
                // testMode=1/2 are checking. We move it back off-screen the
                // moment this loop finishes, same as before, regardless of
                // mode.
                IntPtr insertAfter;
                uint onScreenFlags;
                if (stealFocus)
                {
                    // Original, proven behavior: z-order untouched here
                    // (SetForegroundWindow right below does that instead).
                    insertAfter = IntPtr.Zero;
                    onScreenFlags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
                }
                else
                {
                    // Force topmost z-order (so it's not occluded by
                    // whatever the teacher is looking at) WITHOUT
                    // activating it - no NOZORDER here, we want the
                    // z-order change; HWND_TOPMOST + SWP_NOACTIVATE is
                    // the combination that does that.
                    insertAfter = HWND_TOPMOST;
                    onScreenFlags = SWP_NOSIZE | SWP_NOACTIVATE;
                }
                SetWindowPos(hwnd, insertAfter, targetX, targetY, 0, 0, onScreenFlags);
                if (stealFocus)
                {
                    SetForegroundWindow(hwnd);
                    BringWindowToTop(hwnd);
                }
                Thread.Sleep(300);

                uint[] userIds = partCtrl.GetParticipantsList();
                if (userIds == null || userIds.Length == 0)
                {
                    SetStatus("No participants found.");
                    return 0;
                }

                // DEBUG: dump real SDK-reported state for every participant
                // before we touch Pin/UnPin or screenshots at all, so we can
                // see ground truth instead of guessing from screenshots.
                StringBuilder debugSb = new StringBuilder();
                debugSb.AppendLine($"Participants ({userIds.Length}):");
                foreach (uint dbgUid in userIds)
                {
                    IUserInfoDotNetWrap dbgInfo = partCtrl.GetUserByUserID(dbgUid);
                    if (dbgInfo == null)
                    {
                        debugSb.AppendLine($"  uid={dbgUid}  <GetUserByUserID returned null>");
                        continue;
                    }
                    bool dbgIsHost = dbgInfo.IsHost();
                    bool dbgIsMySelf = dbgInfo.IsMySelf();
                    bool dbgIsVideoOn = dbgInfo.IsVideoOn();
                    debugSb.AppendLine($"  uid={dbgUid}  IsHost={dbgIsHost}  IsMySelf={dbgIsMySelf}  IsVideoOn={dbgIsVideoOn}");
                }
                TerminalLog("Participant debug dump:\n" + debugSb.ToString());

                string captureDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, captureDirName);
                Directory.CreateDirectory(captureDir);
                foreach (string old in Directory.GetFiles(captureDir, "*.png"))
                {
                    try { File.Delete(old); } catch { /* ignore - stale file from a previous run */ }
                }

                _captureNames.Clear();
                _offCamUids.Clear();

                int saved = 0, skipped = 0;
                foreach (uint uid in userIds)
                {
                    IUserInfoDotNetWrap info = partCtrl.GetUserByUserID(uid);
                    if (info == null) { skipped++; continue; }

                    // Exclusion via real SDK metadata, not image/name guessing:
                    // skip the bot itself and whoever is host (the teacher).
                    if (info.IsMySelf() || info.IsHost()) { skipped++; continue; }

                    // The .NET wrapper exposes this as GetUserNameW, not
                    // GetUserName: the C++ header's GetUserName is a Win32
                    // macro that expands to the W variant under UNICODE,
                    // and the generated wrapper inherited the expanded
                    // name. Confirmed against the referenced assembly's
                    // own metadata, where it is one of the eleven members
                    // of IUserInfoDotNetWrap.
                    string name = null;
                    try { name = info.GetUserNameW(); }
                    catch { /* fall through to the uid placeholder */ }
                    if (string.IsNullOrWhiteSpace(name)) name = "user" + uid;
                    _captureNames[uid] = name.Trim();

                    // A camera that is off is a fact the SDK already
                    // knows, so don't spend a pin and 1.2 seconds taking a
                    // screenshot of a name badge to find out. At a dozen
                    // students with half of them off camera this is the
                    // difference between a 15-second capture and an
                    // 8-second one.
                    if (!info.IsVideoOn())
                    {
                        _offCamUids.Add(uid);
                        continue;
                    }

                    SDKError pinErr = videoCtrl.PinVideoToFirstView(uid);
                    if (pinErr != SDKError.SDKERR_SUCCESS) { skipped++; continue; }
                    // 400ms wasn't enough - got a blank white "switching"
                    // placeholder frame instead of real video. Give it more
                    // time to actually render the newly-pinned stream.
                    Thread.Sleep(1200);

                    Bitmap bmp = CaptureWindowToBitmap(hwnd);
                    if (bmp != null)
                    {
                        // uid only - see _captureNames for why the name
                        // stays out of the filename.
                        string path = Path.Combine(captureDir, $"student_{uid}.png");
                        bmp.Save(path, ImageFormat.Png);
                        bmp.Dispose();
                        saved++;
                    }

                    videoCtrl.UnPinVideoFromFirstView(uid);
                }

                // Done - send the window back off-screen so the teacher
                // never sees it between captures.
                uint flags = SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE;
                SetWindowPos(hwnd, IntPtr.Zero, OFFSCREEN_X, OFFSCREEN_Y, 0, 0, flags);

                string modeLabel = testMode == "0" ? "" : $" [TEST {testMode}]";
                SetStatus($"Captured {saved} student(s){modeLabel}, {_offCamUids.Count} off camera, " +
                          $"skipped {skipped} (teacher/bot/failed) -> {captureDir}");
                if (_offCamUids.Count > 0)
                {
                    TerminalLog("Camera off: " + string.Join(", ", _offCamUids.Select(DisplayNameFor)));
                }
                return saved;
            }
            catch (Exception ex)
            {
                SetStatus("Capture failed: " + ex.Message);
            }
            return 0;
        }

        /// What the teacher reads for a participant: the Zoom display
        /// name if we have one, the uid if we don't.
        private string DisplayNameFor(uint uid)
        {
            string name;
            return _captureNames.TryGetValue(uid, out name) && !string.IsNullOrEmpty(name)
                ? name
                : "user" + uid;
        }

        private void OnMeetingStatusChanged(MeetingStatus status, int iResult)
        {
            switch (status)
            {
                case MeetingStatus.MEETING_STATUS_WAITINGFORHOST:
                    SetStatus(T("Waiting for the host to start the meeting...", "Menunggu host memulai rapat..."));
                    break;

                case MeetingStatus.MEETING_STATUS_INMEETING:
                    SetStatus(T("In the meeting.", "Sudah di dalam rapat."));
                    SetJoinedUi(true);
                    // Confirmed tonight: PrintWindow needs the window to be
                    // genuinely foreground/unoccluded at the MOMENT of capture
                    // (Zoom's GPU rendering pauses otherwise), but between
                    // captures it's safe - and better for the teacher - to
                    // keep it off-screen. CapturePerStudent() flashes it to
                    // foreground itself and sends it back off-screen when done,
                    // so it's fine to relocate it off-screen right after join.
                    var hideTimer = new System.Windows.Forms.Timer { Interval = 1500 };
                    hideTimer.Tick += (s, e) =>
                    {
                        hideTimer.Stop();
                        HideMeetingWindow();
                    };
                    hideTimer.Start();
                    break;

                case MeetingStatus.MEETING_STATUS_ENDED:
                case MeetingStatus.MEETING_STATUS_DISCONNECTING:
                    {
                        string reason = EndReasons.ContainsKey(iResult) ? EndReasons[iResult] : null;
                        SetStatus(reason != null
                            ? T("Left meeting: ", "Keluar dari rapat: ") + reason
                            : T("Left meeting.", "Keluar dari rapat."));
                        SetJoinedUi(false);
                        break;
                    }

                case MeetingStatus.MEETING_STATUS_FAILED:
                    {
                        string hint = JoinFailHints.ContainsKey(iResult) ? JoinFailHints[iResult] : null;
                        SetStatus(hint != null
                            ? $"Couldn't join (code {iResult}): {hint}"
                            : $"Couldn't join (code {iResult}).");
                        SetJoinedUi(false);
                        break;
                    }
            }
        }
    }
}
