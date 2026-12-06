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
