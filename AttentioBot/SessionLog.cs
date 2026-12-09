// Real, persisted evaluation sessions - the data behind the Evaluation
// Log screen (EvaluationLog.dc.html). The mockup shows four hard-coded
// example rows ("Period 3 - Algebra II" and friends); none of that is
// invented here. A row only exists once an actual meeting with at least
// one real Classify result has ended, and every number on it (student
// count, duration, dominant expression) is computed from that meeting's
// own captures.
//
// Stored as plain JSON next to the exe, same approach as AppSettings.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;

namespace Attentio
{
    /// One capture (one Classify result) as persisted in the log.
    public sealed class SlideSnapshot
    {
        public int Id { get; set; }
        public DateTime CapturedAt { get; set; }
        public Dictionary<string, int> Counts { get; set; } = new Dictionary<string, int>();

        /// The slide segment this capture was taken in; 0 for a one-off
        /// manual capture. Sessions saved before segments existed read back
        /// as 0, which is exactly right for them.
        public int SegmentId { get; set; }

        /// Per-student results, empty on sessions saved before
        /// attribution existed.
        public List<StudentObservation> Students { get; set; } = new List<StudentObservation>();

        public int Total()
        {
            return Counts == null ? 0 : Counts.Values.Sum();
        }
    }

    /// One evaluation session: the class/lecture the teacher named, the
    /// meeting it ran in, and every capture taken during it.
    public sealed class SessionRecord
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string ClassName { get; set; } = "";
        public string LectureName { get; set; } = "";
        public string MeetingId { get; set; } = "";
        public DateTime StartedAt { get; set; } = DateTime.Now;
        public int DurationSeconds { get; set; }
        public List<SlideSnapshot> Slides { get; set; } = new List<SlideSnapshot>();

        /// "Class 1 - Algebra II", or whichever half the teacher filled in.
        public string Title()
        {
            string a = (ClassName ?? "").Trim();
            string b = (LectureName ?? "").Trim();
            if (a.Length > 0 && b.Length > 0) return a + "  \u00b7  " + b;
            if (a.Length > 0) return a;
            if (b.Length > 0) return b;
            return "Untitled session";
        }

        /// The largest number of students any single capture actually
        /// evaluated - the honest answer to "how big was this class", given
        /// the pipeline only ever sees who was on screen at capture time.
        public int StudentCount()
        {
            if (Slides == null || Slides.Count == 0) return 0;
            return Slides.Max(s => s.Total());
        }

        /// Dominant expression across every capture in the session.
        public KeyValuePair<string, int> Dominant()
        {
            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int grand = 0;
            if (Slides != null)
            {
                foreach (var slide in Slides)
                {
                    if (slide.Counts == null) continue;
                    foreach (var kv in slide.Counts)
                    {
                        int existing;
                        totals[kv.Key] = totals.TryGetValue(kv.Key, out existing) ? existing + kv.Value : kv.Value;
                        grand += kv.Value;
                    }
                }
            }
            if (grand == 0) return new KeyValuePair<string, int>("unclear", 0);

            string bestKey = null;
            int bestVal = -1;
            foreach (var kv in totals)
            {
                if (kv.Value > bestVal) { bestKey = kv.Key; bestVal = kv.Value; }
            }
            int pct = (int)Math.Round(bestVal * 100.0 / grand);
            return new KeyValuePair<string, int>(bestKey ?? "unclear", pct);
        }

        public TimeSpan Duration()
        {
            return TimeSpan.FromSeconds(Math.Max(0, DurationSeconds));
        }
    }

    /// Reads and writes attentio_sessions.json. Every operation is
    /// best-effort: a corrupt or unreadable log degrades to "no sessions
    /// yet" rather than taking the app down on startup.
    internal static class SessionLog
    {
        private static string FilePath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "attentio_sessions.json"); }
        }

        public static List<SessionRecord> Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new List<SessionRecord>();
                string json = File.ReadAllText(FilePath);
                if (string.IsNullOrWhiteSpace(json)) return new List<SessionRecord>();
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var list = serializer.Deserialize<List<SessionRecord>>(json);
                if (list == null) return new List<SessionRecord>();

                // JavaScriptSerializer writes DateTimes as UTC and reads
                // them back as UTC too, so a session saved at 19:30 local
                // reads back as 12:30 and every date in the log is off by
                // the machine's offset. Put them back in local time.
                foreach (var record in list)
                {
                    record.StartedAt = ToLocal(record.StartedAt);
                    if (record.Slides == null) continue;
                    foreach (var slide in record.Slides) slide.CapturedAt = ToLocal(slide.CapturedAt);
                }
                return list;
            }
            catch
            {
                return new List<SessionRecord>();
            }
        }

        private static DateTime ToLocal(DateTime value)
        {
            return value.Kind == DateTimeKind.Utc ? value.ToLocalTime() : value;
        }

        public static void Save(List<SessionRecord> sessions)
        {
            try
            {
                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                File.WriteAllText(FilePath, serializer.Serialize(sessions ?? new List<SessionRecord>()));
            }
            catch
            {
                /* best-effort - never lose a meeting over a disk hiccup */
            }
        }

        /// Newest first, which is the order the log screen lists them in.
        public static void Append(SessionRecord record)
        {
            if (record == null) return;
            var all = Load();
            all.Insert(0, record);
            Save(all);
        }

        /// Inserts the session, or replaces the stored copy with the same
        /// Id. Sessions are written as soon as the teacher names one - the
        /// log subtitle promises "past and current meetings" - and then
        /// updated in place when the meeting that filled them ends.
        public static void Upsert(SessionRecord record)
        {
            if (record == null) return;
            var all = Load();
            int at = all.FindIndex(r => r.Id == record.Id);
            if (at >= 0) all[at] = record; else all.Insert(0, record);
            Save(all);
        }

        public static void Remove(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            var all = Load();
            all.RemoveAll(r => r.Id == id);
            Save(all);
        }
    }
}
