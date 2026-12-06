// One palette for the whole app, so the Light/Dark switch in Settings
// reaches every screen instead of just the join form.
//
// Most of Attentio's UI is owner-drawn, which makes a live switch simpler
// than it sounds: painting code reads Theme.* at draw time, so a repaint is
// all those surfaces need. The exceptions are colours WinForms stores as a
// property - a Panel's BackColor, a RoundedButton's DesignBackColor - which
// were set once at build time. Restyle() walks the control tree and remaps
// those from the outgoing palette to the incoming one.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Attentio
{
    internal static class Theme
    {
        public static bool IsDark { get; private set; }

        // --- Tokens --------------------------------------------------
        /// Cards, headers, the page itself - the design puts them all on
        /// the same plane and separates them with hairlines instead.
        public static Color Surface = Color.White;
        /// Window background. Same value as Surface in both themes; kept
        /// as its own token so a future design can lift one off the other.
        public static Color PageBg = Color.White;
        /// Inset fills: counter pills, segmented-toggle tracks, wells.
        public static Color SurfaceAlt = Color.FromArgb(0xF5, 0xF6, 0xF8);
        /// Primary text.
        public static Color Ink = Color.FromArgb(0x11, 0x18, 0x27);
        /// Secondary text - still readable, less loud.
        public static Color InkSoft = Color.FromArgb(0x37, 0x41, 0x51);
        /// Captions and metadata.
        public static Color Muted = Color.FromArgb(0x9A, 0xA1, 0xAB);
        /// Field labels and section eyebrows.
        public static Color MutedStrong = Color.FromArgb(0x6B, 0x72, 0x80);
        /// Footnotes, empty-state dots, the quietest text on screen.
        public static Color Faint = Color.FromArgb(0xC3, 0xC8, 0xD0);
        /// Input and control outlines.
        public static Color Border = Color.FromArgb(0xE5, 0xE7, 0xEB);
        /// Card outlines - a shade lighter than Border.
        public static Color BorderSoft = Color.FromArgb(0xEE, 0xF0, 0xF3);
        /// Hairline rules between sections.
        public static Color Divider = Color.FromArgb(0xF0, 0xF1, 0xF3);
        /// Text field fill.
        public static Color InputBg = Color.FromArgb(0xFB, 0xFB, 0xFC);
        /// Hover wash on quiet buttons.
        public static Color Hover = Color.FromArgb(0xF9, 0xFA, 0xFB);
        /// Hover wash on icon buttons and rows.
        public static Color HoverStrong = Color.FromArgb(0xF3, 0xF4, 0xF6);
        /// Selected nav item / brand-tinted wash.
        public static Color SelectedWash = Color.FromArgb(0xEF, 0xF6, 0xFF);
        /// Disabled control text.
        public static Color DisabledInk = Color.FromArgb(0x9C, 0xA3, 0xAF);
        /// The one accent, straight from the mockup.
        public static Color Brand = Color.FromArgb(0x3B, 0x82, 0xF6);
        /// Pressed/hover state for the accent. Darker in light, lighter in
        /// dark, so the button always moves toward the page it sits on.
        public static Color BrandHover = Color.FromArgb(0x2F, 0x6F, 0xDE);

        // Status colours read the same on either background, so they are
        // fixed: a green that means connected and a red that means stop.
        public static readonly Color Good = Color.FromArgb(0x10, 0xB9, 0x81);
        public static readonly Color Warn = Color.FromArgb(0xF5, 0x9E, 0x0B);
        public static readonly Color Danger = Color.FromArgb(0xEF, 0x44, 0x44);
        public static readonly Color DangerHover = Color.FromArgb(0xDC, 0x26, 0x26);

        /// Outgoing colour (as ARGB) -> incoming colour, rebuilt on each
        /// Apply(). Null until the first Apply().
        private static Dictionary<int, Color> _remap;

        static Theme() { AssignTokens(false); }

        /// Switches palette and records how the old colours map onto the
        /// new, so Restyle() can fix up colours held in properties.
        public static void Apply(bool dark)
        {
            if (dark == IsDark && _remap != null) return;

            var before = Snapshot();
            AssignTokens(dark);
            var after = Snapshot();

            var map = new Dictionary<int, Color>();
            for (int i = 0; i < before.Length; i++)
            {
                int key = before[i].ToArgb();
                if (key == after[i].ToArgb()) continue;   // token didn't move
                if (map.ContainsKey(key)) continue;       // earliest token wins
                map.Add(key, after[i]);
            }
            _remap = map;
        }

        /// Token values in a fixed order. Where two tokens share a colour
        /// in one theme (Surface and PageBg are both white in Light), the
        /// one listed first decides what that colour becomes - which is why
        /// Surface leads.
        private static Color[] Snapshot()
        {
            return new[]
            {
                Surface, PageBg, SurfaceAlt, Ink, InkSoft, Muted, MutedStrong, Faint,
                Border, BorderSoft, Divider, InputBg, Hover, HoverStrong,
                SelectedWash, DisabledInk, Brand, BrandHover,
            };
        }

        private static void AssignTokens(bool dark)
        {
            IsDark = dark;
            if (!dark)
            {
                // Exact values from the mockup's CSS (Menu.dc.html /
                // InMeeting.dc.html), not re-eyeballed.
                Surface = Color.White;
                PageBg = Color.White;
                SurfaceAlt = Color.FromArgb(0xF5, 0xF6, 0xF8);
                Ink = Color.FromArgb(0x11, 0x18, 0x27);
                InkSoft = Color.FromArgb(0x37, 0x41, 0x51);
                Muted = Color.FromArgb(0x9A, 0xA1, 0xAB);
                MutedStrong = Color.FromArgb(0x6B, 0x72, 0x80);
                Faint = Color.FromArgb(0xC3, 0xC8, 0xD0);
                Border = Color.FromArgb(0xE5, 0xE7, 0xEB);
                BorderSoft = Color.FromArgb(0xEE, 0xF0, 0xF3);
                Divider = Color.FromArgb(0xF0, 0xF1, 0xF3);
                InputBg = Color.FromArgb(0xFB, 0xFB, 0xFC);
                Hover = Color.FromArgb(0xF9, 0xFA, 0xFB);
                HoverStrong = Color.FromArgb(0xF3, 0xF4, 0xF6);
                SelectedWash = Color.FromArgb(0xEF, 0xF6, 0xFF);
                DisabledInk = Color.FromArgb(0x9C, 0xA3, 0xAF);
                Brand = Color.FromArgb(0x3B, 0x82, 0xF6);
                BrandHover = Color.FromArgb(0x2F, 0x6F, 0xDE);
            }
            else
            {
                // No .dc.html in this project defines a dark theme, so this
                // is built to the same structure rather than copied from a
                // design file: one plane for page and cards, text stepping
                // down in four weights, borders that read without glowing.
                // Every value is distinct within the palette, which is what
                // lets the remap in Apply() stay unambiguous.
                Surface = Color.FromArgb(0x1B, 0x1E, 0x24);
                PageBg = Color.FromArgb(0x1B, 0x1E, 0x24);
                SurfaceAlt = Color.FromArgb(0x24, 0x28, 0x30);
                Ink = Color.FromArgb(0xED, 0xEF, 0xF2);
                InkSoft = Color.FromArgb(0xC7, 0xCC, 0xD4);
                Muted = Color.FromArgb(0x8B, 0x93, 0xA1);
                MutedStrong = Color.FromArgb(0xA2, 0xAA, 0xB8);
                Faint = Color.FromArgb(0x5D, 0x65, 0x72);
                Border = Color.FromArgb(0x33, 0x38, 0x42);
                BorderSoft = Color.FromArgb(0x2A, 0x2F, 0x38);
                Divider = Color.FromArgb(0x26, 0x2A, 0x33);
                InputBg = Color.FromArgb(0x20, 0x24, 0x2B);
                Hover = Color.FromArgb(0x23, 0x27, 0x2F);
                HoverStrong = Color.FromArgb(0x2C, 0x31, 0x3B);
                SelectedWash = Color.FromArgb(0x1C, 0x2E, 0x4A);
                DisabledInk = Color.FromArgb(0x76, 0x7E, 0x8B);
                Brand = Color.FromArgb(0x3B, 0x82, 0xF6);
                BrandHover = Color.FromArgb(0x5B, 0x9C, 0xFF);
            }
        }

        // --- Helpers --------------------------------------------------
        public static Color Mix(Color a, Color b, float amount)
        {
            if (amount < 0f) amount = 0f;
            if (amount > 1f) amount = 1f;
            return Color.FromArgb(
                (int)Math.Round(a.R + (b.R - a.R) * amount),
                (int)Math.Round(a.G + (b.G - a.G) * amount),
                (int)Math.Round(a.B + (b.B - a.B) * amount));
        }

        public static Color Lighten(Color c, float amount) { return Mix(c, Color.White, amount); }

        // Status tints - the green "connected" pill, the amber warning,
        // the red Leave button. The design only specifies the Light
        // pastels, so Dark derives its own from the same accent hue
        // instead: a wash of the accent into the card it sits on. Pasting
        // #ecfdf5 onto a dark card would glare.
        /// Tinted fill behind a status pill.
        public static Color TintBg(Color lightPastel, Color accent)
        {
            return IsDark ? Mix(Surface, accent, 0.20f) : lightPastel;
        }

        /// Outline of a status pill.
        public static Color TintBorder(Color lightPastel, Color accent)
        {
            return IsDark ? Mix(Surface, accent, 0.40f) : lightPastel;
        }

        /// Text or icon on a TintBg fill.
        public static Color TintInk(Color lightInk, Color accent)
        {
            return IsDark ? Lighten(accent, 0.45f) : lightInk;
        }

        /// Walks a control tree after Apply(), remapping the colours that
        /// are stored as properties rather than read at paint time, then
        /// repaints so the owner-drawn surfaces pick up the new tokens.
        public static void Restyle(Control root)
        {
            if (root == null) return;

            if (_remap != null)
            {
                root.BackColor = Remap(root.BackColor);

                // Text colour needs two special cases before the remap.
                //
                // Pure white is label text sitting on a brand or danger
                // fill, and that fill is the same in both themes - so it
                // stays white. Without this it would match the Surface
                // token and come back as the dark page colour, i.e. near
                // black text on a blue button.
                //
                // The system's near-black is what a control reports when
                // it never set a ForeColor of its own. No token maps it,
                // and it is unreadable on a dark page, so pin those to Ink;
                // from then on they carry a token value and remap normally.
                int fore = root.ForeColor.ToArgb();
                if (fore != Color.White.ToArgb())
                {
                    root.ForeColor = fore == SystemColors.ControlText.ToArgb()
                                  || fore == SystemColors.WindowText.ToArgb()
                        ? Ink
                        : Remap(root.ForeColor);
                }

                var button = root as RoundedButton;
                if (button != null)
                {
                    button.DesignBackColor = Remap(button.DesignBackColor);
                    button.HoverBackColor = Remap(button.HoverBackColor);
                    button.BorderColor = Remap(button.BorderColor);
                }

                var input = root as RoundedInputPanel;
                if (input != null)
                {
                    input.BorderColorNormal = Remap(input.BorderColorNormal);
                    input.BorderColorFocused = Remap(input.BorderColorFocused);
                }

                var prompt = root as PromptTextBox;
                if (prompt != null)
                {
                    prompt.PromptColor = Remap(prompt.PromptColor);
                    prompt.ValueColor = Remap(prompt.ValueColor);
                    prompt.RefreshColors();
                }

                var select = root as RoundedSelect;
                if (select != null)
                {
                    select.BorderColor = Remap(select.BorderColor);
                    select.FillColor = Remap(select.FillColor);
                    select.HoverFillColor = Remap(select.HoverFillColor);
                }

                var link = root as LinkLabel;
                if (link != null)
                {
                    link.LinkColor = Remap(link.LinkColor);
                    link.ActiveLinkColor = Remap(link.ActiveLinkColor);
                    link.VisitedLinkColor = Remap(link.VisitedLinkColor);
                }
            }

            foreach (Control child in root.Controls) Restyle(child);
            root.Invalidate(true);
        }

        private static Color Remap(Color c)
        {
            Color mapped;
            return _remap != null && _remap.TryGetValue(c.ToArgb(), out mapped) ? mapped : c;
        }
    }
}
