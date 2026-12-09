// Teacher-editable app preferences, persisted as plain JSON next to the
// exe. Kept deliberately separate from Settings.cs, which only reads the
// IT-provisioned zoom_app.env credentials (SDK key/secret, Gemini key) -
// this file is for the handful of things a teacher can actually change
// themselves from the Settings screen.
using System;
using System.IO;
using System.Web.Script.Serialization;

namespace Attentio
{
    public sealed class AppSettings
    {
        public string GeminiModel { get; set; } = KnownModels[0];
        public bool NotificationSoundEnabled { get; set; } = true;
        public bool ThemeIsDark { get; set; } = false;
        public bool LanguageIsIndonesian { get; set; } = false;

        /// Minutes between automatic captures while a slide segment is
        /// running. The teacher arms a segment from the overlay and the app
        /// samples the room on this interval until she ends it. Clamped on
        /// use, not here - a hand-edited JSON of 0 would otherwise spin the
        /// pipeline continuously.
        public int CaptureIntervalMinutes { get; set; } = 5;

        /// Turn the virtual display on when Attentio opens and off when it
        /// closes. Off by default - toggling a device needs administrator
        /// rights, so leaving this on means a UAC prompt twice a session.
        public bool AutoManageVirtualDisplay { get; set; } = false;

        /// PnP instance ID of the virtual display to manage, as picked in
        /// Settings. Empty means "none chosen", and nothing is touched.
        public string VirtualDisplayInstanceId { get; set; } = "";

        // Mirrors the Rust side's DEFAULT_MODEL + its hardcoded fallback
        // (attentio_vision/src/vision.rs) - kept here as the single list so
        // the Settings screen can never offer a model the pipeline doesn't
        // actually know about.
        public static readonly string[] KnownModels =
        {
            "gemini-3.5-flash-lite",
            "gemini-2.0-flash-lite",
        };

        /// A detached copy of everything a teacher can change.
        ///
        /// Settings edits a copy so backing out changes nothing, and hands
        /// a copy back so the caller never ends up holding the same
        /// instance the screen is still writing into. It did, and that made
        /// every comparison on the next save answer "nothing changed" -
        /// which is how switching to Dark stopped repainting anything.
        public AppSettings Clone()
        {
            return new AppSettings
            {
                GeminiModel = GeminiModel,
                NotificationSoundEnabled = NotificationSoundEnabled,
                ThemeIsDark = ThemeIsDark,
                LanguageIsIndonesian = LanguageIsIndonesian,
                AutoManageVirtualDisplay = AutoManageVirtualDisplay,
                VirtualDisplayInstanceId = VirtualDisplayInstanceId,
                CaptureIntervalMinutes = CaptureIntervalMinutes,
            };
        }

        private static string FilePath =>
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio_app_settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(FilePath))
                {
                    string json = File.ReadAllText(FilePath);
                    var serializer = new JavaScriptSerializer();
                    var loaded = serializer.Deserialize<AppSettings>(json);
                    if (loaded != null) return loaded;
                }
            }
            catch { /* corrupt or unreadable file - fall back to defaults rather than crash startup */ }
            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                var serializer = new JavaScriptSerializer();
                File.WriteAllText(FilePath, serializer.Serialize(this));
            }
            catch { /* best-effort - a save failure shouldn't take the app down */ }
        }
    }
}
