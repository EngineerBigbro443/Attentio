// Thin P/Invoke boundary into attentio_vision.dll (the Rust cdylib).
// Keep this file as the ONLY place that declares [DllImport] signatures
// for the Rust side, so the C#/Rust contract lives in one spot as the
// real vision pipeline (YOLO, image compositing, Gemini calls) gets added.
//
// attentio_vision.dll must sit next to Attentio.exe at runtime - same
// rule as the native Zoom SDK DLLs, so just drop it in the output folder
// (or add a <None Include> copy rule in Attentio.csproj once it's stable).
using System;
using System.Runtime.InteropServices;

namespace Attentio
{
    internal static class RustInterop
    {
        [DllImport("attentio_vision.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int attentio_ping(int x);

        [DllImport("attentio_vision.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr attentio_version();

        [DllImport("attentio_vision.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern void attentio_free_string(IntPtr s);

        // Marshaling `string` here with CharSet.Ansi turns each C# string
        // into a null-terminated ANSI buffer - fine for our plain Windows
        // paths, which never contain non-ASCII characters.
        [DllImport("attentio_vision.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr attentio_run_pipeline(string capturesDir, string modelPath, string outputDir);

        // numTiles is Rust's `usize` -> UIntPtr (pointer-width, matches on
        // x64). gridCols/gridRows/tileW/tileH are Rust's `u32` -> uint.
        // modelOverride may be passed as null to use the Rust side's
        // built-in default model name.
        [DllImport("attentio_vision.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr attentio_classify_composite(
            string compositePath,
            UIntPtr numTiles,
            uint gridCols,
            uint gridRows,
            uint tileW,
            uint tileH,
            string apiKey,
            string modelOverride);

        public static int Ping(int x) => attentio_ping(x);

        public static string Version()
        {
            IntPtr ptr = attentio_version();
            if (ptr == IntPtr.Zero) return null;
            try
            {
                return Marshal.PtrToStringAnsi(ptr);
            }
            finally
            {
                attentio_free_string(ptr);
            }
        }

        /// Returns a JSON string: either the PipelineResult (images_processed,
        /// faces_accepted, faces_excluded_fake, crop_paths, composite_path,
        /// class_counts, grid_cols, grid_rows, tile_w, tile_h) or
        /// {"error": "..."} - this never throws from the Rust side itself
        /// (panics are caught there and turned into the error JSON), only
        /// normal .NET P/Invoke failures can throw here.
        public static string RunPipeline(string capturesDir, string modelPath, string outputDir)
        {
            IntPtr ptr = attentio_run_pipeline(capturesDir, modelPath, outputDir);
            if (ptr == IntPtr.Zero) return "{\"error\":\"null result from Rust\"}";
            try
            {
                return Marshal.PtrToStringAnsi(ptr);
            }
            finally
            {
                attentio_free_string(ptr);
            }
        }

        /// Sends the composite grid image to Gemini in one request and
        /// classifies every tile. gridCols/gridRows/tileW/tileH/numTiles
        /// should come straight from the RunPipeline JSON result
        /// (grid_cols/grid_rows/tile_w/tile_h/faces_accepted) - the exact
        /// geometry the composite was actually built with.
        ///
        /// Returns a JSON string: either the GeminiResult (classifications,
        /// class_counts, log - a line-by-line activity log meant to be
        /// dumped straight into a terminal-style panel) or {"error": "..."}.
        /// modelOverride may be null to use the built-in default model.
        public static string ClassifyComposite(
            string compositePath,
            int numTiles,
            uint gridCols,
            uint gridRows,
            uint tileW,
            uint tileH,
            string apiKey,
            string modelOverride)
        {
            IntPtr ptr = attentio_classify_composite(
                compositePath,
                (UIntPtr)numTiles,
                gridCols,
                gridRows,
                tileW,
                tileH,
                apiKey,
                modelOverride);
            if (ptr == IntPtr.Zero) return "{\"error\":\"null result from Rust\"}";
            try
            {
                return Marshal.PtrToStringAnsi(ptr);
            }
            finally
            {
                attentio_free_string(ptr);
            }
        }
    }
}
