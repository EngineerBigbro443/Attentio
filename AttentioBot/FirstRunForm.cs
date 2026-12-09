// The screen a teacher sees the first time Attentio runs on their laptop.
//
// Until now the installer opened Explorer on the install folder and left
// the teacher to copy zoom_app.env.example, rename it, and hand-edit
// three keys into it in Notepad. That is a reasonable thing to ask of a
// developer and an unreasonable thing to ask of anybody else - and it is
// the very first thing the app ever asks them to do.
//
// This asks for the same three values in a form, says where each one
// comes from, and writes the file itself. Nothing is prefilled: if a key
// is already saved the box says so and an empty box leaves it untouched,
// so a secret never has to be shown on screen to be kept.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;

namespace Attentio
{
    internal sealed class FirstRunForm : Form
    {
        private const string ZoomConsoleUrl = "https://marketplace.zoom.us/";
        private const string GeminiConsoleUrl = "https://aistudio.google.com/apikey";

        private RoundedInputPanel _zoomKey;
        private RoundedInputPanel _zoomSecret;
        private RoundedInputPanel _gemini;
        private Label _lblError;

        private readonly bool _hadZoom;
        private readonly bool _hadGemini;

        public FirstRunForm()
        {
            _hadZoom = Settings.HasZoomCredentials();
            _hadGemini = !string.IsNullOrEmpty(Settings.LoadGeminiApiKey(out string _));
            BuildUi();
        }

        /// Opens the setup screen. Returns true when the Zoom pair is in
        /// place afterwards, whether it was saved just now or was already
        /// there and the teacher only came back for the Gemini key.
        public static bool RunSetup(IWin32Window owner)
        {
            using (var form = new FirstRunForm())
            {
                form.ShowDialog(owner);
                return Settings.HasZoomCredentials();
            }
        }

        private void BuildUi()
        {
            float d = Dpi.Scale(this);
            Func<float, int> P = v => (int)Math.Round(v * d);

            Text = Loc.T("Set up Attentio", "Siapkan Attentio");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.PageBg;
            AutoScaleMode = AutoScaleMode.None;
            ClientSize = new Size(P(640), P(640));

            string iconPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio.ico");
            if (File.Exists(iconPath))
            {
                try { Icon = new Icon(iconPath); } catch { /* default icon is fine */ }
            }

            int pad = P(32);
            int cardW = ClientSize.Width - pad * 2;
            int y = P(26);

            var title = new Label
            {
                Text = Loc.T("Two keys, and Attentio is ready", "Dua kunci, lalu Attentio siap"),
                Left = pad, Top = y, Width = cardW, Height = P(32),
                Font = new Font("Segoe UI", 15f, FontStyle.Bold),
                ForeColor = Theme.Ink, BackColor = Color.Transparent,
            };
            y += P(34);

            var blurb = new Label
            {
                Text = Loc.T(
                    "These are stored in a plain text file next to Attentio on this laptop. "
                    + "They are never sent anywhere except to Zoom and Google when the app talks to them.",
                    "Keduanya disimpan dalam berkas teks biasa di samping Attentio di laptop ini. "
                    + "Tidak pernah dikirim ke mana pun selain ke Zoom dan Google saat aplikasi menghubungi mereka."),
                Left = pad, Top = y, Width = cardW, Height = P(40),
                Font = new Font("Segoe UI", 9f),
                ForeColor = Theme.MutedStrong, BackColor = Color.Transparent,
            };
            y += P(52);

            // --- Zoom -----------------------------------------------------
            y = AddSectionHeader(pad, y, cardW, P,
                Loc.T("1.  Zoom Meeting SDK", "1.  Zoom Meeting SDK"),
                Loc.T("Required - Attentio cannot join a meeting without this pair. "
                      + "Create a Meeting SDK app on the Zoom App Marketplace and copy its Client ID and Client Secret.",
                      "Wajib - Attentio tidak bisa masuk rapat tanpa pasangan ini. "
                      + "Buat aplikasi Meeting SDK di Zoom App Marketplace, lalu salin Client ID dan Client Secret-nya."),
                ZoomConsoleUrl, Loc.T("Open the Zoom Marketplace", "Buka Zoom Marketplace"));

            _zoomKey = NewField(pad, y, cardW, P, false,
                _hadZoom ? Loc.T("already saved - leave blank to keep it", "sudah tersimpan - kosongkan untuk tetap memakainya")
                         : Loc.T("Client ID (SDK key)", "Client ID (kunci SDK)"));
            y += P(46);

            _zoomSecret = NewField(pad, y, cardW, P, true,
                _hadZoom ? Loc.T("already saved - leave blank to keep it", "sudah tersimpan - kosongkan untuk tetap memakainya")
                         : Loc.T("Client Secret", "Client Secret"));
            y += P(60);

            // --- Gemini ---------------------------------------------------
            y = AddSectionHeader(pad, y, cardW, P,
                Loc.T("2.  Google Gemini", "2.  Google Gemini"),
                Loc.T("Needed to read expressions. You can skip it now and add it later - "
                      + "the app will still join meetings and capture, it just won't classify.",
                      "Diperlukan untuk membaca ekspresi. Bisa dilewati dulu dan diisi nanti - "
                      + "aplikasinya tetap bisa masuk rapat dan menangkap, hanya tidak mengklasifikasi."),
                GeminiConsoleUrl, Loc.T("Get a Gemini API key", "Ambil kunci API Gemini"));

            _gemini = NewField(pad, y, cardW, P, true,
                _hadGemini ? Loc.T("already saved - leave blank to keep it", "sudah tersimpan - kosongkan untuk tetap memakainya")
                           : Loc.T("API key", "Kunci API"));
            y += P(52);

            _lblError = new Label
            {
                Left = pad, Top = y, Width = cardW, Height = P(36),
                Font = new Font("Segoe UI", 9f),
                ForeColor = Theme.Danger, BackColor = Color.Transparent,
            };

            // --- Buttons --------------------------------------------------
            int btnTop = ClientSize.Height - P(64);
            var save = new RoundedButton
            {
                Text = Loc.T("Save and continue", "Simpan dan lanjutkan"),
                Left = ClientSize.Width - pad - P(170), Top = btnTop,
                Width = P(170), Height = P(40), CornerRadius = P(10),
                DesignBackColor = Theme.Brand, HoverBackColor = Theme.BrandHover,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            };
            save.Click += Save_Click;

            var later = new RoundedButton
            {
                Text = Loc.T("Not now", "Nanti saja"),
                Left = save.Left - P(118), Top = btnTop,
                Width = P(108), Height = P(40), CornerRadius = P(10),
                DesignBackColor = Theme.Surface, HoverBackColor = Theme.Hover,
                BorderColor = Theme.Border, BorderThickness = 1,
                ForeColor = Theme.InkSoft,
                Font = new Font("Segoe UI", 9.5f),
            };
            later.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(title);
            Controls.Add(blurb);
            Controls.Add(_lblError);
            Controls.Add(later);
            Controls.Add(save);
            AcceptButton = save;
        }

        private int AddSectionHeader(int left, int top, int width, Func<float, int> P,
                                     string heading, string detail, string url, string linkText)
        {
            var head = new Label
            {
                Text = heading, Left = left, Top = top, Width = width, Height = P(22),
                Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
                ForeColor = Theme.Ink, BackColor = Color.Transparent,
            };
            var body = new Label
            {
                Text = detail, Left = left, Top = top + P(22), Width = width - P(10), Height = P(36),
                Font = new Font("Segoe UI", 8.75f),
                ForeColor = Theme.MutedStrong, BackColor = Color.Transparent,
            };
            var link = new LinkLabel
            {
                Text = linkText, Left = left, Top = top + P(58), Width = width, Height = P(18),
                Font = new Font("Segoe UI", 8.75f),
                LinkColor = Theme.Brand, ActiveLinkColor = Theme.BrandHover,
                BackColor = Color.Transparent,
            };
            link.LinkClicked += (s, e) =>
            {
                // The teacher asked for this by clicking it; nothing is
                // sent, it only opens their browser on the right page.
                try { Process.Start(url); }
                catch (Exception ex) { ShowError(ex.Message); }
            };

            Controls.Add(head);
            Controls.Add(body);
            Controls.Add(link);
            return top + P(82);
        }

        private RoundedInputPanel NewField(int left, int top, int width, Func<float, int> P,
                                           bool isPassword, string prompt)
        {
            var field = new RoundedInputPanel(isPassword)
            {
                Left = left, Top = top, Width = width, Height = P(38),
                CornerRadius = P(9),
                Prompt = prompt,
            };
            Controls.Add(field);
            return field;
        }

        private void ShowError(string message)
        {
            _lblError.Text = message ?? "";
            _lblError.Visible = !string.IsNullOrEmpty(message);
        }

        private void Save_Click(object sender, EventArgs e)
        {
            ShowError(null);

            string key = _zoomKey.Value.Trim();
            string secret = _zoomSecret.Value.Trim();
            string gemini = _gemini.Value.Trim();

            // One of the pair filled in and not the other is almost always
            // a half-finished paste rather than a deliberate choice.
            bool wantsZoom = key.Length > 0 || secret.Length > 0;
            if (wantsZoom && (key.Length == 0 || secret.Length == 0))
            {
                ShowError(Loc.T("Fill in both the Client ID and the Client Secret, or leave both blank.",
                                "Isi Client ID dan Client Secret dua-duanya, atau kosongkan dua-duanya."));
                return;
            }
            if (!wantsZoom && !_hadZoom && gemini.Length == 0)
            {
                ShowError(Loc.T("Nothing to save yet. Add the Zoom pair, or choose Not now.",
                                "Belum ada yang bisa disimpan. Isi pasangan Zoom, atau pilih Nanti saja."));
                return;
            }

            // A pasted key that still carries its surrounding quotes or a
            // stray newline is the single commonest way this goes wrong.
            key = Clean(key); secret = Clean(secret); gemini = Clean(gemini);

            if (!Settings.SaveCredentials(
                    key.Length > 0 ? key : null,
                    secret.Length > 0 ? secret : null,
                    gemini.Length > 0 ? gemini : null,
                    out string error))
            {
                ShowError(error);
                return;
            }

            DialogResult = DialogResult.OK;
            Close();
        }

        private static string Clean(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return value.Trim().Trim('"', '\'').Replace("\r", "").Replace("\n", "").Trim();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            // A hairline under the header, the same device the rest of the
            // app uses to separate a title from the form below it.
            float d = Dpi.Scale(this);
            int pad = (int)Math.Round(32 * d);
            using (var pen = new Pen(Theme.Divider, 1))
            {
                int y = (int)Math.Round(120 * d);
                e.Graphics.SmoothingMode = SmoothingMode.None;
                e.Graphics.DrawLine(pen, pad, y, ClientSize.Width - pad, y);
            }
        }
    }
}
