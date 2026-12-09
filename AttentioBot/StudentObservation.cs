// What the pipeline concluded about one student in one capture.
//
// Until now a capture collapsed straight into a label -> count
// dictionary and the identity was thrown away on purpose. The dosen
// asked for per-student results, so the mapping is kept instead - it was
// always recoverable, it was simply being discarded: attentio_vision
// returns crop_paths in the same order it composites the grid, and
// gemini.rs returns one classification per tile in that same order, so
// crop_paths[i] and tile_index i+1 are the same student.
using System;

namespace Attentio
{
    /// One student, one capture.
    public sealed class StudentObservation
    {
        /// Zoom's user id. Stable within a meeting, not across meetings.
        public uint Uid { get; set; }

        /// Zoom display name at capture time.
        public string Name { get; set; } = "";

        /// One of attentio_vision's seven expression classes, or empty
        /// when there was nothing to classify (camera off, or no face
        /// found in the screenshot).
        public string Label { get; set; } = "";

        /// The SDK said the camera was switched off. Distinct from a
        /// camera that was on but produced no detectable face.
        public bool CameraOff { get; set; }

        /// Camera on, screenshot taken, but the detector found no face
        /// it would accept.
        public bool NoFaceFound { get; set; }

        /// Mean absolute difference, 0-255, between this capture's face
        /// crop and the previous one for the same student. -1 when there
        /// is no previous crop to compare against.
        public double MotionScore { get; set; } = -1;

        /// This student's crop has been near-identical for several
        /// captures in a row, which is what a frozen frame or a looping
        /// still looks like.
        ///
        /// Deliberately named "suspected". A person reading quietly also
        /// barely moves, and a looping video defeats pixel comparison
        /// outright. This is a prompt for the teacher to look, never a
        /// finding that the student is absent.
        public bool SuspectedStatic { get; set; }

        /// How many consecutive comparisons have come back near-identical.
        public int StaticStreak { get; set; }
    }
}
