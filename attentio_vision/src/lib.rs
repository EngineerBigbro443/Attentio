// attentio_vision — Rust side of the Attentio hybrid.
//
// This crate compiles to attentio_vision.dll with a plain C ABI
// (#[no_mangle] + extern "C"), so the C# app can call it directly
// via [DllImport("attentio_vision.dll")] — no IPC, same process.

mod gemini;
mod vision;

use std::ffi::{CStr, CString};
use std::os::raw::c_char;
use std::panic;
use std::path::Path;

/// Simplest possible check: pass an int in, get a predictable int back.
/// C# signature: [DllImport("attentio_vision.dll")] static extern int attentio_ping(int x);
#[no_mangle]
pub extern "C" fn attentio_ping(x: i32) -> i32 {
    x + 1
}

/// Returns a heap-allocated, null-terminated UTF-8 string owned by Rust.
/// The caller (C#) MUST pass the returned pointer to attentio_free_string
/// when done with it, or the allocation leaks.
/// C# signature: [DllImport("attentio_vision.dll")] static extern IntPtr attentio_version();
#[no_mangle]
pub extern "C" fn attentio_version() -> *mut c_char {
    let s = CString::new("attentio_vision 0.1.0 (rust)").unwrap();
    s.into_raw()
}

/// Frees a string previously returned by this library. Always call this
/// from C# after marshaling the string out with Marshal.PtrToStringAnsi,
/// otherwise every call leaks the Rust-side allocation.
/// C# signature: [DllImport("attentio_vision.dll")] static extern void attentio_free_string(IntPtr s);
#[no_mangle]
pub extern "C" fn attentio_free_string(s: *mut c_char) {
    if s.is_null() {
        return;
    }
    unsafe {
        drop(CString::from_raw(s));
    }
}

/// Runs the full capture-pipeline: reads every student_*.png in
/// `captures_dir`, detects faces with the YOLO model at `model_path`,
/// crops/excludes, and writes a composite grid + individual crops into
/// `output_dir`.
///
/// Returns a heap-allocated JSON string (always valid JSON - either the
/// PipelineResult on success, or {"error": "..."} on failure, including a
/// Rust panic). Caller MUST pass the result to attentio_free_string.
///
/// C# signature:
///   [DllImport("attentio_vision.dll", CharSet = CharSet.Ansi)]
///   static extern IntPtr attentio_run_pipeline(string capturesDir, string modelPath, string outputDir);
#[no_mangle]
pub extern "C" fn attentio_run_pipeline(
    captures_dir: *const c_char,
    model_path: *const c_char,
    output_dir: *const c_char,
) -> *mut c_char {
    let result = panic::catch_unwind(|| {
        let captures_dir = unsafe { CStr::from_ptr(captures_dir) }
            .to_string_lossy()
            .to_string();
        let model_path = unsafe { CStr::from_ptr(model_path) }
            .to_string_lossy()
            .to_string();
        let output_dir = unsafe { CStr::from_ptr(output_dir) }
            .to_string_lossy()
            .to_string();

        if let Err(e) = std::fs::create_dir_all(&output_dir) {
            return format!("{{\"error\":\"Couldn't create output dir: {}\"}}", escape_json(&e.to_string()));
        }

        match vision::run_pipeline(Path::new(&captures_dir), Path::new(&model_path), Path::new(&output_dir)) {
            Ok(r) => serde_json::to_string(&r)
                .unwrap_or_else(|e| format!("{{\"error\":\"JSON encode failed: {}\"}}", escape_json(&e.to_string()))),
            Err(e) => format!("{{\"error\":\"{}\"}}", escape_json(&e)),
        }
    });

    finish(result)
}

/// Sends the composite grid image at `composite_path` to Gemini in one
/// request, classifying every one of its `num_tiles` face tiles (arranged
/// `grid_cols` x `grid_rows`, each `tile_w` x `tile_h` px - same numbers
/// attentio_run_pipeline's JSON result already reports back as
/// faces_accepted/grid_cols/grid_rows/tile_w/tile_h, so C# just forwards
/// them here unchanged). `api_key` is the team's GEMINI_API_KEY (from
/// zoom_app.env, same pattern as the Zoom SDK credentials - loaded by C#,
/// just passed through here rather than this crate reading its own env
/// file). `model_override` may be null/empty to use the built-in default.
///
/// Returns a heap-allocated JSON string: either the GeminiResult (including
/// its own `log` array of activity lines for display in a log/terminal
/// panel) on success, or {"error": "..."} on failure. Caller MUST pass the
/// result to attentio_free_string.
///
/// C# signature:
///   [DllImport("attentio_vision.dll", CharSet = CharSet.Ansi)]
///   static extern IntPtr attentio_classify_composite(
///       string compositePath, UIntPtr numTiles, uint gridCols, uint gridRows,
///       uint tileW, uint tileH, string apiKey, string modelOverride);
#[no_mangle]
pub extern "C" fn attentio_classify_composite(
    composite_path: *const c_char,
    num_tiles: usize,
    grid_cols: u32,
    grid_rows: u32,
    tile_w: u32,
    tile_h: u32,
    api_key: *const c_char,
    model_override: *const c_char,
) -> *mut c_char {
    let result = panic::catch_unwind(|| {
        let composite_path = unsafe { CStr::from_ptr(composite_path) }
            .to_string_lossy()
            .to_string();
        let api_key = unsafe { CStr::from_ptr(api_key) }
            .to_string_lossy()
            .to_string();
        let model_override_owned = if model_override.is_null() {
            None
        } else {
            let s = unsafe { CStr::from_ptr(model_override) }
                .to_string_lossy()
                .to_string();
            if s.trim().is_empty() {
                None
            } else {
                Some(s)
            }
        };

        match gemini::classify_composite(
            Path::new(&composite_path),
            num_tiles,
            grid_cols,
            grid_rows,
            tile_w,
            tile_h,
            &api_key,
            model_override_owned.as_deref(),
        ) {
            Ok(r) => serde_json::to_string(&r)
                .unwrap_or_else(|e| format!("{{\"error\":\"JSON encode failed: {}\"}}", escape_json(&e.to_string()))),
            Err(e) => format!("{{\"error\":\"{}\"}}", escape_json(&e)),
        }
    });

    finish(result)
}

fn finish(result: std::thread::Result<String>) -> *mut c_char {
    let json = match result {
        Ok(s) => s,
        Err(panic_payload) => {
            let msg = panic_payload
                .downcast_ref::<&str>()
                .map(|s| s.to_string())
                .or_else(|| panic_payload.downcast_ref::<String>().cloned())
                .unwrap_or_else(|| "unknown panic".to_string());
            format!("{{\"error\":\"internal panic: {}\"}}", escape_json(&msg))
        }
    };

    CString::new(json)
        .unwrap_or_else(|_| CString::new("{\"error\":\"result contained a NUL byte\"}").unwrap())
        .into_raw()
}

fn escape_json(s: &str) -> String {
    s.replace('\\', "\\\\").replace('"', "\\\"").replace('\n', "\\n")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn ping_adds_one() {
        assert_eq!(attentio_ping(41), 42);
    }
}
