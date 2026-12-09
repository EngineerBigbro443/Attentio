// Loads ZOOM_SDK_KEY / ZOOM_SDK_SECRET from a plain KEY=VALUE text file
// sitting next to the exe (zoom_app.env). These are YOUR TEAM's Meeting
// SDK app credentials (from marketplace.zoom.us), not the teacher's own
// Zoom login - keeping them in a gitignored file next to the exe means
// they never land in source control, and the teacher never has to see
// or type them.
using System;
using System.Collections.Generic;
using System.IO;

namespace Attentio
{
    internal class Settings
    {
        public string SdkKey { get; private set; }
        public string SdkSecret { get; private set; }

        public static Settings Load(out string error)
        {
            error = null;
            var values = LoadRawValues(out string loadError);
            if (values == null)
            {
                error = loadError;
                return null;
            }

            values.TryGetValue("ZOOM_SDK_KEY", out string sdkKey);
            values.TryGetValue("ZOOM_SDK_SECRET", out string sdkSecret);

            if (string.IsNullOrWhiteSpace(sdkKey) || string.IsNullOrWhiteSpace(sdkSecret))
            {
                error = "zoom_app.env is missing ZOOM_SDK_KEY or ZOOM_SDK_SECRET.";
                return null;
            }

            return new Settings { SdkKey = sdkKey, SdkSecret = sdkSecret };
        }

        /// Reads GEMINI_API_KEY from the same zoom_app.env file. Separate
        /// from Load() deliberately - joining a meeting shouldn't fail just
        /// because the Gemini key isn't set yet, so this is only checked
        /// when the Classify button is actually clicked.
        public static string LoadGeminiApiKey(out string error)
        {
            error = null;
            var values = LoadRawValues(out string loadError);
            if (values == null)
            {
                error = loadError;
                return null;
            }

            values.TryGetValue("GEMINI_API_KEY", out string apiKey);
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                error = "zoom_app.env is missing GEMINI_API_KEY.";
                return null;
            }

            return apiKey;
        }

        /// Reads ATTENTIO_CAPTURE_TEST from zoom_app.env (the Capture
        /// positioning experiment - see PROJECT_NOTES.md). Defaults to "0"
        /// (normal behavior) if the file, or the key, is missing - this is
        /// a temporary test knob, not a required setting, so it must never
        /// block Load()/joining a meeting.
        public static string GetCaptureTestMode()
        {
            var values = LoadRawValues(out string _);
            if (values != null && values.TryGetValue("ATTENTIO_CAPTURE_TEST", out string mode)
                && !string.IsNullOrWhiteSpace(mode))
            {
                return mode.Trim();
            }
            return "0";
        }

        /// True when the file exists and holds a usable Zoom SDK pair.
        /// Gemini is checked separately: a missing Gemini key stops
        /// classification, not joining, so it must not gate startup.
        public static bool HasZoomCredentials()
        {
            var values = LoadRawValues(out string _);
            if (values == null) return false;
            values.TryGetValue("ZOOM_SDK_KEY", out string key);
            values.TryGetValue("ZOOM_SDK_SECRET", out string secret);
            return !string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(secret);
        }

        public static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "zoom_app.env"); }
        }

        /// Writes the three keys into zoom_app.env, creating it if needed.
        ///
        /// Rewrites lines in place rather than regenerating the file, so
        /// comments, blank lines, key order and anything else already in
        /// there (ATTENTIO_CAPTURE_TEST, for one) all survive. A null
        /// argument means "leave whatever is already there alone", which
        /// is how the setup screen can save the Zoom pair without wiping
        /// a Gemini key the teacher filled in earlier.
        public static bool SaveCredentials(string zoomKey, string zoomSecret,
                                           string geminiKey, out string error)
        {
            error = null;
            var wanted = new Dictionary<string, string>();
            if (zoomKey != null) wanted["ZOOM_SDK_KEY"] = zoomKey.Trim();
            if (zoomSecret != null) wanted["ZOOM_SDK_SECRET"] = zoomSecret.Trim();
            if (geminiKey != null) wanted["GEMINI_API_KEY"] = geminiKey.Trim();
            if (wanted.Count == 0) return true;

            try
            {
                var lines = new List<string>();
                if (File.Exists(FilePath)) lines.AddRange(File.ReadAllLines(FilePath));

                var written = new HashSet<string>();
                for (int i = 0; i < lines.Count; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    if (!wanted.ContainsKey(key)) continue;
                    lines[i] = key + "=" + wanted[key];
                    written.Add(key);
                }

                foreach (var pair in wanted)
                {
                    if (written.Contains(pair.Key)) continue;
                    lines.Add(pair.Key + "=" + pair.Value);
                }

                // Via a temp file so a failure part-way through cannot
                // leave a half-written credentials file behind.
                string temp = FilePath + ".tmp";
                File.WriteAllLines(temp, lines);
                if (File.Exists(FilePath)) File.Delete(FilePath);
                File.Move(temp, FilePath);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = Loc.T(
                    "Couldn't write zoom_app.env - Attentio needs to run as administrator to save it here.",
                    "Gagal menulis zoom_app.env - Attentio perlu dijalankan sebagai administrator untuk menyimpannya di sini.");
                return false;
            }
            catch (Exception ex)
            {
                error = Loc.T("Couldn't write zoom_app.env: ", "Gagal menulis zoom_app.env: ") + ex.Message;
                return false;
            }
        }

        private static Dictionary<string, string> LoadRawValues(out string error)
        {
            error = null;
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string path = Path.Combine(exeDir, "zoom_app.env");

            if (!File.Exists(path))
            {
                error = "zoom_app.env not found next to the exe. Copy zoom_app.env.example to "
                       + "zoom_app.env and fill in the required keys.";
                return null;
            }

            var values = new Dictionary<string, string>();
            foreach (string rawLine in File.ReadAllLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim().Trim('"');
                values[key] = value;
            }
            return values;
        }
    }
}
