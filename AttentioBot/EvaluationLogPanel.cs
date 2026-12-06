// The Evaluation Log screen (EvaluationLog.dc.html): the app's landing
// screen after the loading splash. Lists real saved sessions from
// attentio_sessions.json - the mockup's four example rows are placeholders
// and are NOT reproduced; an empty log says so plainly instead.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Attentio
{
    public sealed class SessionEventArgs : EventArgs
    {
        public SessionRecord Session { get; private set; }
        public SessionEventArgs(SessionRecord session) { Session = session; }
    }

    public sealed class NewSessionEventArgs : EventArgs
    {
        public string ClassName { get; private set; }
        public string LectureName { get; private set; }
        public NewSessionEventArgs(string className, string lectureName)
        {
            ClassName = className;
            LectureName = lectureName;
        }
    }

    /// The small trash affordance on each log row, drawn from the mockup's
    /// inline SVG rather than a glyph font.
    internal sealed class TrashButton : Control
    {
        private bool _hover;

        public TrashButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Size = new Size(30, 30);   // overridden per-DPI by the caller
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

            if (_hover)
            {
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 8))
                using (var brush = new SolidBrush(Theme.TintBg(Color.FromArgb(0xFE, 0xF2, 0xF2), Theme.Danger)))
                    g.FillPath(brush, path);
            }

            Color stroke = _hover ? Theme.DangerHover : Theme.Muted;
            float icon = Math.Max(11f, Math.Min(Width, Height) * 0.5f);
            float k = icon / 24f;
            float ox = (Width - icon) / 2f, oy = (Height - icon) / 2f;
            using (var pen = new Pen(stroke, Math.Max(1.2f, icon / 9f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                // M3 6h18
                g.DrawLine(pen, ox + 3 * k, oy + 6 * k, ox + 21 * k, oy + 6 * k);
                // lid handle
                g.DrawLines(pen, new[]
                {
                    new PointF(ox + 8 * k, oy + 6 * k),
                    new PointF(ox + 8 * k, oy + 4 * k),
                    new PointF(ox + 10 * k, oy + 2 * k),
                    new PointF(ox + 14 * k, oy + 2 * k),
                    new PointF(ox + 16 * k, oy + 4 * k),
                    new PointF(ox + 16 * k, oy + 6 * k),
                });
                // can body
                g.DrawLines(pen, new[]
                {
                    new PointF(ox + 19 * k, oy + 6 * k),
                    new PointF(ox + 18 * k, oy + 20 * k),
                    new PointF(ox + 16 * k, oy + 22 * k),
                    new PointF(ox + 8 * k, oy + 22 * k),
                    new PointF(ox + 6 * k, oy + 20 * k),
                    new PointF(ox + 5 * k, oy + 6 * k),
                });
            }
        }
    }

    /// Content area to the right of the sidebar on the log screen.
    internal sealed class EvaluationLogPanel : Panel
    {
        /// The teacher filled in the "add" row - start a new session.
        public event EventHandler<NewSessionEventArgs> SessionCreated;
        /// A saved row was clicked - reopen it on the dashboard, read-only.
        public event EventHandler<SessionEventArgs> SessionOpened;

        private readonly FlowLayoutPanel _list;
        private readonly PromptTextBox _txtClass;
        private readonly PromptTextBox _txtLecture;

        // Read-through, not snapshots: a static readonly would freeze
        // whichever palette happened to be live when the type loaded.
        private Label _lblHeading;
        private Label _lblSubhead;

        private static Color Ink { get { return Theme.Ink; } }
        private static Color Muted { get { return Theme.Muted; } }
        private static Color RowBorder { get { return Theme.BorderSoft; } }
        private static Color Divider { get { return Theme.Divider; } }

        /// Rows are built in Reload() at runtime, after WinForms has done
        /// any automatic scaling, so this screen converts its own design
        /// units to real pixels.
        private int P(float v) { return (int)Math.Round(v * Dpi.Scale(this)); }

        public EvaluationLogPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = Theme.Surface;

            // --- Header --------------------------------------------------
            var header = new Panel { Dock = DockStyle.Top, Height = 64, BackColor = Theme.Surface };
            header.Paint += (s, e) =>
            {
                using (var pen = new Pen(Divider))
                    e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
            };
            _lblHeading = new Label
            {
                Left = 28, Top = 16, Width = 420, Height = 22,
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = Ink,
            };
            _lblSubhead = new Label
            {
                Left = 28, Top = 38, Width = 480, Height = 18,
                Font = new Font("Segoe UI", 8f),
                ForeColor = Muted,
            };
            header.Controls.Add(_lblHeading);
            header.Controls.Add(_lblSubhead);

            // --- Scrolling list ------------------------------------------
            _list = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoScroll = true,
                BackColor = Theme.Surface,
                Padding = new Padding(P(28), P(22), P(28), P(22)),
            };
            _list.Resize += (s, e) => SyncRowWidths();

            _txtClass = new PromptTextBox
            {
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9f),
                BackColor = Theme.Surface,
            };
            _txtLecture = new PromptTextBox
            {
                BorderStyle = BorderStyle.None,
                Font = new Font("Segoe UI", 9f),
                BackColor = Theme.Surface,
            };

            // Wired once here, not in BuildAddRow - that runs again on every
            // Reload() and would stack duplicate handlers on these same two
            // reused boxes.
            KeyEventHandler onEnter = (s, e) =>
            {
                if (e.KeyCode != Keys.Enter) return;
                e.SuppressKeyPress = true;
                RaiseCreate();
            };
            _txtClass.KeyDown += onEnter;
            _txtLecture.KeyDown += onEnter;

            Controls.Add(_list);
            Controls.Add(header);

            Reload();
        }

        /// The header and the two reused prompt boxes survive a Reload(),
        /// so their copy is set from here rather than inline at build time.
        public void ApplyLanguage()
        {
            if (_lblHeading != null) _lblHeading.Text = Loc.T("Evaluation log", "Log evaluasi");
            if (_lblSubhead != null)
                _lblSubhead.Text = Loc.T("Saved sessions from past and current meetings",
                                         "Sesi tersimpan dari rapat lalu dan yang sedang berjalan");
            if (_txtClass != null)
            {
                _txtClass.Prompt = Loc.T("Class 1", "Kelas 1");
                _txtClass.Invalidate();
            }
            if (_txtLecture != null)
            {
                _txtLecture.Prompt = Loc.T("Algebra II", "Aljabar II");
                _txtLecture.Invalidate();
            }
        }

        /// Re-reads the log from disk and rebuilds every row.
        public void Reload()
        {
            ApplyLanguage();
            _list.SuspendLayout();
            foreach (Control c in ToArray(_list.Controls))
            {
                _list.Controls.Remove(c);
                // The two prompt boxes are reused across reloads, and
                // disposing a parent disposes its children - so lift them
                // out of the old add row before it goes.
                c.Controls.Remove(_txtClass);
                c.Controls.Remove(_txtLecture);
                c.Dispose();
            }

            _list.Controls.Add(BuildAddRow());

            var sessions = SessionLog.Load();
            if (sessions.Count == 0)
            {
                _list.Controls.Add(new Label
                {
                    Text = Loc.T("No sessions saved yet. Name a class above to start one - it lands here once the meeting ends.",
                                 "Belum ada sesi tersimpan. Beri nama kelas di atas untuk memulai - sesinya masuk ke sini setelah rapat selesai."),
                    Height = P(40),
                    Margin = new Padding(P(2), P(14), P(2), 0),
                    Font = new Font("Segoe UI", 8.25f),
                    ForeColor = Muted,
                });
            }
            else
            {
                foreach (var session in sessions) _list.Controls.Add(BuildSessionRow(session));
            }

            _list.ResumeLayout();
            SyncRowWidths();
        }

        private static Control[] ToArray(Control.ControlCollection collection)
        {
            var copy = new Control[collection.Count];
            collection.CopyTo(copy, 0);
            return copy;
        }

        private void SyncRowWidths()
        {
            int width = _list.ClientSize.Width - _list.Padding.Horizontal - 6;
            if (width < 120) return;
            foreach (Control c in _list.Controls)
            {
                c.Width = width - c.Margin.Horizontal;
                var row = c as Panel;
                if (row != null) RepositionAddRow(row);
            }
        }

        /// The add row's own children are laid out by hand so the lecture
        /// field can stretch and the button stays pinned right.
        private void RepositionAddRow(Panel row)
        {
            if (row.Tag as string != "add") return;
            var button = row.Controls["add_btn"];
            if (button != null) button.Left = row.Width - P(14) - button.Width;
            _txtClass.Left = P(52);
            _txtClass.Width = P(130);
            _txtLecture.Left = P(196);
            int lectureRight = button != null ? button.Left - P(14) : row.Width - P(14);
            _txtLecture.Width = Math.Max(P(60), lectureRight - _txtLecture.Left);
        }

        private Panel BuildAddRow()
        {
            var row = new Panel
            {
                Height = P(54),
                Margin = new Padding(P(2), 0, P(2), P(10)),
                BackColor = Theme.Surface,
                Tag = "add",
            };
            row.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, row.Width - 1, row.Height - 1), P(12)))
                using (var pen = new Pen(Theme.Faint, 1) { DashStyle = DashStyle.Dash })
                    e.Graphics.DrawPath(pen, path);

                // plus badge
                var badge = new Rectangle(P(14), (row.Height - P(26)) / 2, P(26), P(26));
                using (var path = UiPaint.RoundedRect(badge, P(8)))
                using (var brush = new SolidBrush(Theme.SelectedWash))
                    e.Graphics.FillPath(brush, path);
                using (var font = new Font("Segoe UI", 11f, FontStyle.Bold))
                    TextRenderer.DrawText(e.Graphics, "+", font, badge, Theme.Brand,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

                // divider between the class and lecture fields
                using (var pen = new Pen(Theme.Border))
                    e.Graphics.DrawLine(pen, P(188), P(16), P(188), row.Height - P(16));
            };

            _txtClass.Top = (row.Height - _txtClass.Height) / 2;
            _txtLecture.Top = _txtClass.Top;

            var add = new RoundedButton
            {
                Name = "add_btn",
                Text = Loc.T("Add", "Tambah"),
                Width = P(64),
                Height = P(32),
                Top = P(11),
                CornerRadius = P(8),
                DesignBackColor = Theme.Brand,
                HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            add.Click += (s, e) => RaiseCreate();

            row.Controls.Add(_txtClass);
            row.Controls.Add(_txtLecture);
            row.Controls.Add(add);
            RepositionAddRow(row);
            return row;
        }

        private void RaiseCreate()
        {
            string className = _txtClass.Value.Trim();
            string lectureName = _txtLecture.Value.Trim();
            if (className.Length == 0 && lectureName.Length == 0)
            {
                MessageBox.Show(Loc.T("Give the session a class or lecture name first.",
                                      "Beri nama kelas atau mata kuliahnya dulu."),
                    Loc.T("New session", "Sesi baru"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var handler = SessionCreated;
            if (handler != null) handler(this, new NewSessionEventArgs(className, lectureName));
            _txtClass.ResetToPrompt();
            _txtLecture.ResetToPrompt();
        }

        private Panel BuildSessionRow(SessionRecord session)
        {
            var dominant = session.Dominant();
            var style = EmotionPalette.Style(dominant.Key);
            string pillText = EmotionPalette.Label(dominant.Key) + " " + dominant.Value + "%";

            var row = new Panel
            {
                Height = P(64),
                Margin = new Padding(P(2), 0, P(2), P(10)),
                BackColor = Theme.Surface,
                Cursor = Cursors.Hand,
                Tag = "session",
            };

            bool hover = false;
            row.Paint += (s, e) =>
            {
                var g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (var path = UiPaint.RoundedRect(new Rectangle(0, 0, row.Width - 1, row.Height - 1), P(12)))
                {
                    using (var brush = new SolidBrush(hover ? Theme.InputBg : Theme.Surface))
                        g.FillPath(brush, path);
                    using (var pen = new Pen(hover ? Theme.Border : RowBorder))
                        g.DrawPath(pen, path);
                }

                using (var titleFont = new Font("Segoe UI", 9f, FontStyle.Bold))
                using (var metaFont = new Font("Segoe UI", 7.75f))
                {
                    TextRenderer.DrawText(g, session.Title(), titleFont,
                        new Rectangle(P(16), P(12), row.Width - P(230), P(20)), Ink,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis);

                    string meta = session.StartedAt.ToString("MMM d, yyyy") +
                                  "  \u00b7  " + session.StudentCount() + Loc.T(" students", " mahasiswa") +
                                  "  \u00b7  " + session.Duration().ToString(@"hh\:mm\:ss") +
                                  "  \u00b7  " + session.Slides.Count + Loc.T(" captures", " tangkapan");
                    TextRenderer.DrawText(g, meta, metaFont,
                        new Rectangle(P(16), P(34), row.Width - P(230), P(18)), Muted,
                        TextFormatFlags.Left | TextFormatFlags.EndEllipsis);
                }

                // dominant-expression pill, right-aligned before the trash
                using (var pillFont = new Font("Segoe UI", 7.75f, FontStyle.Bold))
                {
                    Size textSize = TextRenderer.MeasureText(g, pillText, pillFont);
                    int pillW = textSize.Width + P(32);
                    int pillH = P(24);
                    int pillX = row.Width - P(54) - pillW;
                    int pillY = (row.Height - pillH) / 2;
                    var pill = new Rectangle(pillX, pillY, pillW, pillH);
                    using (var path = UiPaint.RoundedRect(pill, 999))
                    {
                        using (var brush = new SolidBrush(style.Bg)) g.FillPath(brush, path);
                        using (var pen = new Pen(style.Dot)) g.DrawPath(pen, path);
                    }
                    using (var dotBrush = new SolidBrush(style.Dot))
                        g.FillEllipse(dotBrush, pillX + P(11), pillY + pillH / 2 - P(3), P(6), P(6));
                    TextRenderer.DrawText(g, pillText, pillFont,
                        new Rectangle(pillX + P(20), pillY, pillW - P(26), pillH), style.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
                }
            };

            var trash = new TrashButton
            {
                Width = P(30), Height = P(30),
                Top = (row.Height - P(30)) / 2,
            };
            trash.Click += (s, e) =>
            {
                var confirm = MessageBox.Show(
                    Loc.T("Remove \"" + session.Title() + "\" from the evaluation log?\n\nThis deletes the saved session and its captures.",
                          "Hapus \"" + session.Title() + "\" dari log evaluasi?\n\nIni menghapus sesi tersimpan beserta tangkapannya."),
                    Loc.T("Remove session", "Hapus sesi"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (confirm != DialogResult.Yes) return;
                SessionLog.Remove(session.Id);
                Reload();
            };

            EventHandler enter = (s, e) => { hover = true; row.Invalidate(); };
            EventHandler leave = (s, e) =>
            {
                var local = row.PointToClient(Cursor.Position);
                if (!row.ClientRectangle.Contains(local)) { hover = false; row.Invalidate(); }
            };
            row.MouseEnter += enter;
            row.MouseLeave += leave;
            trash.MouseEnter += enter;
            trash.MouseLeave += leave;

            row.Click += (s, e) =>
            {
                var handler = SessionOpened;
                if (handler != null) handler(this, new SessionEventArgs(session));
            };

            row.Controls.Add(trash);
            row.Resize += (s, e) => { trash.Left = row.Width - P(14) - trash.Width; };
            trash.Left = row.Width - P(14) - trash.Width;
            return row;
        }
    }
}
