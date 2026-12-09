// The real Settings screen, scoped to exactly what the app can actually do
// right now - matches Settings.dc.html's card layout and copy, but every
// control here is wired to something real:
//   - Gemini model -> passed as modelOverride into RustInterop.ClassifyComposite
//   - Notification sound -> SystemSounds.Asterisk on a finished Classify
//   - Theme / Language -> applied live to MainForm on Save
//   - Face detection sensitivity / Auto-manage virtual display are shown
//     but disabled, same as the design mockup: the Rust pipeline hardcodes
//     its thresholds (CONF_THRESHOLD/IOU_THRESHOLD in vision.rs) with no
//     parameter to override them yet, and virtual-display automation isn't
//     built at all - so making either look interactive here would be lying
//     about what the app can do.
//   - Connection rows just reflect whether zoom_app.env actually has the
//     keys Settings.cs/LoadGeminiApiKey() look for - never editable here.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace Attentio
{
    /// Settings is a screen inside the app shell, sharing the sidebar with
    /// the log and the dashboard - as in Settings.dc.html, which shows it
    /// with the gear lit up in the nav rather than as a floating dialog.
    internal sealed class SettingsPanel : UserControl
    {
        /// Raised after the teacher saves; Result holds the new settings.
        public event EventHandler SaveRequested;

        private readonly List<Panel> _cards = new List<Panel>();
        private Panel _scroll;

        // Read-through, not snapshots: a static readonly would freeze
        // whichever palette happened to be live when the type loaded.
        private static Color InkNavy { get { return Theme.Ink; } }
        private static Color MutedGray { get { return Theme.Muted; } }
        private static Color CardBorder { get { return Theme.Divider; } }
        private static Color InputBorder { get { return Theme.Border; } }
        private static Color BrandBlue { get { return Theme.Brand; } }
        private static Color BrandBlueDark { get { return Theme.BrandHover; } }
        private static Color Good { get { return Theme.Good; } }

        public AppSettings Result { get; private set; }

        private readonly AppSettings _working;
        private RoundedSelect _cmbModel;
        private RoundedSelect _cmbDisplay;
        private RoundedSelect _cmbInterval;

        /// The intervals the picker offers, in minutes, in the order it
        /// lists them. Anything else in the settings file is kept as-is
        /// and simply shown as the nearest of these.
        private static readonly int[] IntervalChoices = { 3, 5, 10 };
        private Label _lblDisplayState;
        private RoundedButton _btnDisplayToggle;
        private List<DisplayDevice> _displays = new List<DisplayDevice>();
        private ToggleSwitch _togAutoDisplay;
        private ToggleSwitch _togSound;
        private SegmentedToggle _segTheme;
        private SegmentedToggle _segLanguage;

        public SettingsPanel(AppSettings current)
        {
            // Work on a copy - leaving the screen without saving must not
            // mutate what the caller already has loaded. Clone() rather
            // than a field list here: the list used to miss two fields,
            // which reset automation every time Settings was opened.
            _working = current.Clone();
            BuildUi();
        }

        /// Throws the screen away and builds it again from _working. The
        /// card copy is localized inline, so a rebuild is how a language
        /// change reaches this screen. MainForm posts the call rather than
        /// making it directly: the Save button that triggers it is one of
        /// the controls disposed here, and disposing it inside its own
        /// Click handler takes the handler down with it.
        public void Rebuild()
        {
            SuspendLayout();
            var old = new Control[Controls.Count];
            Controls.CopyTo(old, 0);
            Controls.Clear();
            foreach (var c in old) c.Dispose();
            _cards.Clear();
            BuildUi();
            ResumeLayout(true);
        }

        private void BuildUi()
        {
            // This screen is a plain stack of fixed-size cards with no
            // resize-time layout of its own, so WinForms can scale it for
            // high-DPI displays automatically - cheaper and less
            // error-prone than scaling every constant by hand.
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;

            Dock = DockStyle.Fill;
            BackColor = Theme.Surface;
            Font = new Font("Segoe UI", 9.5f);

            var header = new Panel { Dock = DockStyle.Top, Height = 72, BackColor = Theme.Surface };
            header.Controls.Add(new Label
            {
                Text = Loc.T("Settings", "Pengaturan"),
                Left = 28, Top = 14, Width = 300, Height = 28,
                Font = new Font("Segoe UI", 13f, FontStyle.Bold),
                ForeColor = InkNavy,
            });
            header.Controls.Add(new Label
            {
                Text = Loc.T("What Attentio can adjust right now \u00b7 saved locally on this laptop",
                             "Yang bisa Attentio atur sekarang \u00b7 disimpan di laptop ini"),
                Left = 28, Top = 43, Width = 620, Height = 18,
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = MutedGray,
            });

            var footer = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = Theme.Surface };
            footer.Paint += (s, e) =>
            {
                using (var pen = new Pen(CardBorder))
                    e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
            };
            var btnSave = new RoundedButton
            {
                Text = Loc.T("Save changes", "Simpan perubahan"),
                Width = 160, Height = 40, Top = 12,
                CornerRadius = 9,
                DesignBackColor = BrandBlue,
                HoverBackColor = BrandBlueDark,
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
            };
            btnSave.Click += (s, e) =>
            {
                _working.GeminiModel = _cmbModel.SelectedItem ?? AppSettings.KnownModels[0];
                _working.AutoManageVirtualDisplay = _togAutoDisplay.Checked;
                _working.VirtualDisplayInstanceId = SelectedDisplayId() ?? "";
                _working.NotificationSoundEnabled = _togSound.Checked;
                if (_cmbInterval.SelectedIndex >= 0 && _cmbInterval.SelectedIndex < IntervalChoices.Length)
                    _working.CaptureIntervalMinutes = IntervalChoices[_cmbInterval.SelectedIndex];
                _working.ThemeIsDark = _segTheme.SelectedIndex == 1;
                _working.LanguageIsIndonesian = _segLanguage.SelectedIndex == 1;
                _working.Save();
                // A copy, not _working itself. MainForm keeps what it is
                // given as its current settings, and the next save would
                // otherwise be writing into that same object - so it could
                // never tell what had changed.
                Result = _working.Clone();
                var handler = SaveRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            footer.Resize += (s, e) => btnSave.Left = Math.Max(12, footer.Width - 28 - btnSave.Width);
            footer.Controls.Add(btnSave);
            btnSave.Left = Math.Max(12, footer.Width - 28 - btnSave.Width);

            _scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Theme.Surface };

            int y = 10;
            const int cardW = 580;
            const int cardLeft = 28;

            // --- AI classification ----------------------------------------
            var cardAi = NewCard(cardLeft, y, cardW, 150, Loc.T("AI CLASSIFICATION", "KLASIFIKASI AI"));
            _cmbModel = new RoundedSelect
            {
                Left = cardW - 210, Top = 40, Width = 190, Height = 34,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Font = new Font("Segoe UI", 9f),
            };
            _cmbModel.SetItems(AppSettings.KnownModels);
            int idx = Array.IndexOf(AppSettings.KnownModels, _working.GeminiModel);
            _cmbModel.SelectedIndex = idx >= 0 ? idx : 0;
            cardAi.Controls.Add(LabelPair(10, 40, Loc.T("Gemini model", "Model Gemini"),
                Loc.T("Falls back to Gemini 2.0 Flash Lite automatically if unavailable.",
                      "Otomatis beralih ke Gemini 2.0 Flash Lite kalau tidak tersedia."), 350));
            cardAi.Controls.Add(_cmbModel);

            var divider1 = new Panel
            {
                Left = 10, Top = 88, Width = cardW - 20, Height = 1, BackColor = CardBorder,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            cardAi.Controls.Add(divider1);

            cardAi.Controls.Add(LabelPair(10, 100, Loc.T("Face detection sensitivity", "Sensitivitas deteksi wajah"),
                Loc.T("Lower catches more faces but may include false positives. Not adjustable yet \u2014 hardcoded in the vision pipeline.",
                      "Makin rendah makin banyak wajah tertangkap, tapi bisa salah. Belum bisa diubah \u2014 nilainya tetap di pipeline visi."), 380));
            var lblSens = new Label
            {
                Text = Loc.T("0.35 (fixed)", "0,35 (tetap)"),
                Left = cardW - 120, Top = 104, Width = 100, Height = 20,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = MutedGray,
                Font = new Font("Segoe UI", 9f),
            };
            cardAi.Controls.Add(lblSens);
            _scroll.Controls.Add(cardAi);
            y += cardAi.Height + 14;

            // --- Credentials -------------------------------------------------
            // The same screen the first run shows. Without a way back to it,
            // a mistyped key or a rotated secret would mean editing
            // zoom_app.env by hand - exactly what that screen exists to avoid.
            var cardKeys = NewCard(cardLeft, y, cardW, 108, Loc.T("CREDENTIALS", "KREDENSIAL"));
            cardKeys.Controls.Add(LabelPair(10, 40, Loc.T("Zoom SDK and Gemini keys", "Kunci Zoom SDK dan Gemini"),
                Loc.T("Stored in a text file beside Attentio on this laptop. Saved keys are never shown again - leave a box blank to keep it.",
                      "Disimpan dalam berkas teks di samping Attentio di laptop ini. Kunci tersimpan tidak ditampilkan lagi - kosongkan kotaknya untuk tetap memakainya."), 360));
            var btnKeys = new RoundedButton
            {
                Text = Loc.T("Set up keys", "Atur kunci"),
                Left = cardW - 140, Top = 44, Width = 120, Height = 34,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                CornerRadius = 8,
                DesignBackColor = Theme.Surface,
                BorderColor = InputBorder,
                BorderThickness = 1,
                HoverBackColor = Theme.Hover,
                ForeColor = InkNavy,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            };
            btnKeys.Click += (s2, e2) => FirstRunForm.RunSetup(FindForm());
            cardKeys.Controls.Add(btnKeys);
            _scroll.Controls.Add(cardKeys);
            y += cardKeys.Height + 14;

            // --- Automation --------------------------------------------------
            var cardAuto = NewCard(cardLeft, y, cardW, 276, Loc.T("AUTOMATION", "OTOMATISASI"));

            // 300, not 360: the picker starts at cardW - 260, and these
            // labels are opaque - a wider one paints over it.
            cardAuto.Controls.Add(LabelPair(10, 40, Loc.T("Virtual display", "Layar virtual"),
                Loc.T("Attentio parks the Zoom window here so captures don't flash up on your screen.",
                      "Attentio menaruh jendela Zoom di sini supaya tangkapan tidak berkelip di layar Anda."), 300));
            _cmbDisplay = new RoundedSelect
            {
                Left = cardW - 260, Top = 40, Width = 240, Height = 34,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Font = new Font("Segoe UI", 9f),
            };
            _cmbDisplay.SelectedIndexChanged += (s, e) => RefreshDisplayState();
            cardAuto.Controls.Add(_cmbDisplay);

            _lblDisplayState = new Label
            {
                Left = 10, Top = 84, Width = cardW - 180, Height = 20,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = MutedGray,
                Font = new Font("Segoe UI", 8.5f),
            };
            cardAuto.Controls.Add(_lblDisplayState);

            _btnDisplayToggle = new RoundedButton
            {
                Text = Loc.T("Turn on", "Nyalakan"),
                Left = cardW - 140, Top = 80, Width = 120, Height = 32,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                CornerRadius = 8,
                DesignBackColor = Theme.Surface,
                BorderColor = InputBorder,
                BorderThickness = 1,
                HoverBackColor = Theme.Hover,
                ForeColor = InkNavy,
                Font = new Font("Segoe UI", 8.75f, FontStyle.Bold),
            };
            _btnDisplayToggle.Click += (s, e) => ToggleDisplay();
            cardAuto.Controls.Add(_btnDisplayToggle);

            var divAuto = new Panel
            {
                Left = 10, Top = 124, Width = cardW - 20, Height = 1, BackColor = CardBorder,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            cardAuto.Controls.Add(divAuto);

            cardAuto.Controls.Add(LabelPair(10, 136, Loc.T("Auto-manage virtual display", "Kelola layar virtual otomatis"),
                Loc.T("Turns it on when Attentio opens, off when it closes.",
                      "Nyala saat Attentio dibuka, mati saat ditutup."), 360));
            _togAutoDisplay = new ToggleSwitch
            {
                Left = cardW - 58, Top = 140, Checked = _working.AutoManageVirtualDisplay,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };
            cardAuto.Controls.Add(_togAutoDisplay);

            var lblAutoNote = new Label
            {
                Text = Loc.T("Windows only lets an administrator switch a display device on or off, " +
                             "which is why Attentio asks to run as one when it starts.",
                             "Windows hanya mengizinkan administrator menyalakan atau mematikan perangkat layar, " +
                             "itu sebabnya Attentio minta dijalankan sebagai administrator saat dibuka."),
                Left = 10, Top = 170, Width = cardW - 20, Height = 32,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Theme.Faint,
                Font = new Font("Segoe UI", 8f),
            };
            cardAuto.Controls.Add(lblAutoNote);

            var divInterval = new Panel
            {
                Left = 10, Top = 212, Width = cardW - 20, Height = 1, BackColor = CardBorder,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            cardAuto.Controls.Add(divInterval);

            cardAuto.Controls.Add(LabelPair(10, 226, Loc.T("Capture interval", "Jeda pengambilan"),
                Loc.T("How often Attentio samples the class while a slide segment is running.",
                      "Seberapa sering Attentio mengambil sampel kelas selama satu segmen slide berjalan."), 300));
            _cmbInterval = new RoundedSelect
            {
                Left = cardW - 160, Top = 226, Width = 140, Height = 34,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                Font = new Font("Segoe UI", 9f),
            };
            _cmbInterval.SetItems(IntervalChoices
                .Select(m => Loc.T(m + " minutes", "" + m + " menit"))
                .ToArray());
            // Nearest listed choice, so a value typed straight into the
            // JSON still shows the picker in a sensible position instead
            // of blank.
            int best = 0;
            for (int i = 1; i < IntervalChoices.Length; i++)
            {
                if (Math.Abs(IntervalChoices[i] - _working.CaptureIntervalMinutes) <
                    Math.Abs(IntervalChoices[best] - _working.CaptureIntervalMinutes)) best = i;
            }
            _cmbInterval.SelectedIndex = best;
            cardAuto.Controls.Add(_cmbInterval);

            _scroll.Controls.Add(cardAuto);
            y += cardAuto.Height + 14;

            ReloadDisplays();

            // --- Appearance ---------------------------------------------------
            var cardAppearance = NewCard(cardLeft, y, cardW, 120, Loc.T("APPEARANCE", "TAMPILAN"));
            var lblTheme = new Label
            {
                Text = Loc.T("Theme", "Tema"), Left = 10, Top = 42, Width = 150, Height = 24,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = InkNavy,
            };
            _segTheme = new SegmentedToggle(Loc.T("Light", "Terang"), Loc.T("Dark", "Gelap"))
            {
                Left = cardW - 180, Top = 36, Width = 160,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                SelectedIndex = _working.ThemeIsDark ? 1 : 0,
            };
            cardAppearance.Controls.Add(lblTheme);
            cardAppearance.Controls.Add(_segTheme);

            var divider2 = new Panel
            {
                Left = 10, Top = 76, Width = cardW - 20, Height = 1, BackColor = CardBorder,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            };
            cardAppearance.Controls.Add(divider2);

            var lblLang = new Label
            {
                Text = Loc.T("Language", "Bahasa"), Left = 10, Top = 88, Width = 150, Height = 24,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = InkNavy,
            };
            _segLanguage = new SegmentedToggle("English (US)", "Indonesia")
            {
                Left = cardW - 180, Top = 82, Width = 160,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                SelectedIndex = _working.LanguageIsIndonesian ? 1 : 0,
            };
            cardAppearance.Controls.Add(lblLang);
            cardAppearance.Controls.Add(_segLanguage);
            _scroll.Controls.Add(cardAppearance);
            y += cardAppearance.Height + 14;

            // --- Notifications -------------------------------------------------
            var cardNotif = NewCard(cardLeft, y, cardW, 96, Loc.T("NOTIFICATIONS", "NOTIFIKASI"));
            cardNotif.Controls.Add(LabelPair(10, 40, Loc.T("Play a sound when Classify finishes", "Bunyikan suara saat Klasifikasi selesai"),
                Loc.T("A short chime so you don't have to watch the screen while it runs.",
                      "Bunyi singkat supaya Anda tidak perlu menunggui layar."), 380));
            _togSound = new ToggleSwitch
            {
                Left = cardW - 58, Top = 44, Checked = _working.NotificationSoundEnabled,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
            };
            cardNotif.Controls.Add(_togSound);
            _scroll.Controls.Add(cardNotif);
            y += cardNotif.Height + 14;

            // --- Connection (read-only) ---------------------------------------
            string sdkError, geminiError;
            bool sdkOk = Settings.Load(out sdkError) != null;
            bool geminiOk = !string.IsNullOrEmpty(Settings.LoadGeminiApiKey(out geminiError));

            var cardConn = NewCard(cardLeft, y, cardW, 128, Loc.T("CONNECTION", "KONEKSI"));
            cardConn.Controls.Add(ConnectionRow(10, 40, cardW, "Zoom Meeting SDK", sdkOk));
            cardConn.Controls.Add(ConnectionRow(10, 68, cardW, Loc.T("Gemini API key", "Kunci API Gemini"), geminiOk));
            var lblConnNote = new Label
            {
                Text = Loc.T("Set up by your school's IT once \u2014 not editable here.",
                             "Diatur sekali oleh IT kampus \u2014 tidak bisa diubah di sini."),
                Left = 10, Top = 96, Width = cardW - 20, Height = 18,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                ForeColor = Theme.Faint,
                Font = new Font("Segoe UI", 8f),
            };
            cardConn.Controls.Add(lblConnNote);
            _scroll.Controls.Add(cardConn);
            y += cardConn.Height + 14;

            Controls.Add(_scroll);
            Controls.Add(footer);
            Controls.Add(header);

            _scroll.Resize += (s, e) => SyncCardWidths();
            SyncCardWidths();
        }

        private string SelectedDisplayId()
        {
            int i = _cmbDisplay == null ? -1 : _cmbDisplay.SelectedIndex;
            return i >= 0 && i < _displays.Count ? _displays[i].InstanceId : null;
        }

        /// Re-reads the Display adapter list and repopulates the picker.
        private void ReloadDisplays()
        {
            string error;
            _displays = VirtualDisplay.ListVirtualDisplays(out error);

            var names = new List<string>();
            foreach (var device in _displays) names.Add(device.ToString());
            _cmbDisplay.SetItems(names.ToArray());

            if (_displays.Count == 0)
            {
                _cmbDisplay.Enabled = false;
                _btnDisplayToggle.Enabled = false;
                _togAutoDisplay.Enabled = false;
                _lblDisplayState.ForeColor = MutedGray;
                _lblDisplayState.Text = error != null
                    ? Loc.T("Couldn't read the display list: ", "Gagal membaca daftar layar: ") + error
                    : Loc.T("No virtual display driver found on this PC.",
                            "Tidak ada driver layar virtual di PC ini.");
                return;
            }

            _cmbDisplay.Enabled = true;
            _btnDisplayToggle.Enabled = true;
            _togAutoDisplay.Enabled = true;

            int selected = 0;
            for (int i = 0; i < _displays.Count; i++)
            {
                if (!string.Equals(_displays[i].InstanceId, _working.VirtualDisplayInstanceId,
                        StringComparison.OrdinalIgnoreCase)) continue;
                selected = i;
                break;
            }
            _cmbDisplay.SelectedIndex = selected;
            RefreshDisplayState();
        }

        private void RefreshDisplayState()
        {
            string id = SelectedDisplayId();
            if (id == null) return;

            var device = VirtualDisplay.FindByInstanceId(id);
            if (device == null)
            {
                _lblDisplayState.Text = Loc.T("This display is no longer attached.",
                                          "Layar ini sudah tidak terpasang.");
                _btnDisplayToggle.Enabled = false;
                return;
            }

            bool on = !device.IsDisabled;
            _btnDisplayToggle.Enabled = true;
            _btnDisplayToggle.Text = on ? Loc.T("Turn off", "Matikan") : Loc.T("Turn on", "Nyalakan");
            _lblDisplayState.ForeColor = on ? Good : MutedGray;
            _lblDisplayState.Text = Loc.T("Currently ", "Saat ini ") + device.StatusText().ToLowerInvariant() +
                                    (VirtualDisplay.IsElevated() ? ""
                                        : Loc.T("  \u00b7  changing it needs permission",
                                                "  \u00b7  mengubahnya perlu izin"));
        }

        private void ToggleDisplay()
        {
            string id = SelectedDisplayId();
            if (id == null) return;

            var device = VirtualDisplay.FindByInstanceId(id);
            if (device == null) { RefreshDisplayState(); return; }

            bool turnOn = device.IsDisabled;
            _btnDisplayToggle.Enabled = false;
            _lblDisplayState.ForeColor = MutedGray;
            _lblDisplayState.Text = turnOn ? Loc.T("Turning on...", "Menyalakan...")
                                          : Loc.T("Turning off...", "Mematikan...");
            Application.DoEvents();

            string error;
            bool ok = VirtualDisplay.SetEnabled(id, turnOn, out error);
            RefreshDisplayState();
            if (ok) return;

            _lblDisplayState.ForeColor = Theme.Danger;
            _lblDisplayState.Text = error ?? Loc.T("The change didn't take.", "Perubahan tidak berhasil.");
        }

        /// Cards stretch to the screen's width rather than sitting at a
        /// fixed dialog width - their right-hand controls are anchored, so
        /// they ride along.
        private void SyncCardWidths()
        {
            if (_scroll == null) return;
            int width = _scroll.ClientSize.Width - 56;
            if (width < 360) width = 360;
            foreach (Panel card in _cards) card.Width = width;
        }

        private Panel NewCard(int left, int top, int width, int height, string headerText)
        {
            var card = new Panel
            {
                Left = left, Top = top, Width = width, Height = height,
                BackColor = Theme.Surface,
            };
            // Owner-drawn rounded border, consistent with the rest of the app
            // (plain Panel.BorderStyle can't do rounded corners either).
            card.Paint += (s, e) =>
            {
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var rect = new Rectangle(0, 0, card.Width - 1, card.Height - 1);
                using (var path = UiPaint.RoundedRect(rect, 12))
                using (var pen = new Pen(CardBorder, 1))
                {
                    e.Graphics.DrawPath(pen, path);
                }
            };
            var header = new Label
            {
                Text = headerText,
                Left = 10, Top = 14, Width = width - 20, Height = 16,
                Font = new Font("Segoe UI", 7.5f, FontStyle.Bold),
                ForeColor = MutedGray,
            };
            card.Controls.Add(header);
            _cards.Add(card);
            return card;
        }

        /// `width` matters: these labels are opaque, so one that overruns
        /// its row paints over whatever control sits to its right.
        ///
        /// The subtitle is measured rather than pinned to one line. The
        /// card widths were drawn around the English copy, and the
        /// Indonesian runs longer - at a fixed height the overflow is cut
        /// off mid-word instead of wrapping. Two lines is the ceiling, and
        /// every card has the vertical slack for it.
        private Control LabelPair(int left, int top, string title, string subtitle, int width = 300)
        {
            var subFont = new Font("Segoe UI", 7.75f);
            int subHeight = 18;
            if (!string.IsNullOrEmpty(subtitle))
            {
                Size measured = TextRenderer.MeasureText(subtitle, subFont,
                    new Size(width - 2, 0), TextFormatFlags.WordBreak);
                subHeight = Math.Max(18, Math.Min(34, measured.Height + 2));
            }

            var container = new Panel
            {
                Left = left, Top = top, Width = width, Height = 18 + subHeight,
                BackColor = Color.Transparent,
            };
            var lblTitle = new Label
            {
                Text = title, Left = 0, Top = 0, Width = width, Height = 18,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = InkNavy,
            };
            var lblSub = new Label
            {
                Text = subtitle, Left = 0, Top = 18, Width = width, Height = subHeight,
                Font = subFont, ForeColor = MutedGray,
            };
            container.Controls.Add(lblTitle);
            container.Controls.Add(lblSub);
            return container;
        }

        private Control ConnectionRow(int left, int top, int cardWidth, string label, bool ok)
        {
            var container = new Panel
            {
                Left = left, Top = top, Width = cardWidth - 20, Height = 22,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = Color.Transparent,
            };
            var lbl = new Label
            {
                Text = label, Left = 0, Top = 0, Width = 200, Height = 20,
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), ForeColor = InkNavy,
            };
            var status = new Label
            {
                Text = ok ? Loc.T("● Configured", "● Terpasang")
                          : Loc.T("● Not configured", "● Belum terpasang"),
                Left = container.Width - 160, Top = 2, Width = 160, Height = 18,
                Anchor = AnchorStyles.Top | AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleRight,
                ForeColor = ok ? Good : Theme.Danger,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            };
            container.Controls.Add(lbl);
            container.Controls.Add(status);
            return container;
        }
    }
}
