# Attentio — Project Notes

## What exists and works right now
- `ZoomBotTest/` — a Windows C# (.NET Framework 4.8) WinForms app that:
  - Authenticates to the Zoom Meeting SDK by generating its own JWT in-process (`JwtGenerator.cs`, reads `ZOOM_SDK_KEY`/`ZOOM_SDK_SECRET` from `zoom_app.env` next to the exe — never commit the real file, only `zoom_app.env.example`)
  - Shows a tiny window: Meeting ID + Passcode fields, Join/Leave buttons, a status label
  - Actually joins a real Zoom meeting (tested, confirmed working)
  - Hides the Zoom SDK's own rendered meeting window after joining (`HideMeetingWindow()` in `MainForm.cs`, via `GetUIController().GetMeetingUIWnd()` + `user32.dll ShowWindow(SW_HIDE)`), so the teacher never sees a second Zoom window
  - All native SDK DLLs load correctly (`native/` folder, flattened into build output via `<Link>` metadata in `ZoomBotTest.csproj` — they must sit next to the exe or `Initialize()` fails with `SDKERR_MODULE_LOAD_FAILED`)
  - The wrapper DLL (`zoom_sdk_dotnet_wrap.dll`) was built from the SDK's own `zoom_sdk_c_sharp_wrap.sln` — **must build the x64 version**, not x86/Win32, and needed the VS2019 (v142) C++ build tools installed as an extra component

## The dead end we hit tonight
The **Windows C# Meeting SDK wrapper does not expose per-participant raw video frames.**
Checked every `*_dotnet_wrap.h` header in the SDK zip to confirm this (not a guess):
- `meeting_video_dotnet_wrap.h` — only Pin/Spotlight/Mute, no raw data
- `meeting_recording_dotnet_wrap.h` — only "record whole meeting to an MP4 file," no raw frame callback
- `customized_ui_mgr_dotnet_wrap.h` — `CreateVideoContainer()` exists but requires `HasLicense()` (a Zoom-granted license we almost certainly don't have), and even then it renders visually into a window rather than handing over raw pixel bytes

The raw-frame-per-participant callback API (`createRenderer`, `subscribe`, YUV buffers) that your friend's Python bot (`bot/zoom_bot.py`, using `py-zoom-meeting-sdk` on Linux) relies on **only exists in the Linux SDK's Python bindings** — it is not present in this Windows C# package as officially shipped.

## Options going forward (not decided yet)
1. **Extend the C++/CLI wrapper ourselves.** We have the full wrapper source (`sdk_wrapper_source/`) and already successfully compiled it tonight. Could add real raw-frame bindings by wiring up `h/rawdata/rawdata_renderer_interface.h` and exposing a new callback to C#. Real native C++ work, not a one-night task, but the architecturally "right" fix if staying on Windows.
2. **Use the Linux/Python bot your friend wrote.** It already has real per-participant raw video subscription implemented and is more complete — just never tested against an actual Zoom meeting. Means bringing Docker/WSL2 back in.
3. **Fall back to screenshotting the bot's own gallery view window** (same window-capture technique the friend's repo already supports as its non-bot fallback), and let Gemini's prompt do the filtering (ignore the teacher's tile and the bot's own tile) instead of pixel-level cropping. Fastest to prove end-to-end tonight; least clean long-term.

## On switching to Rust (my take, see chat for full reasoning)
The bottleneck tonight was a **missing SDK capability**, not a performance/memory problem — Rust doesn't fix a feature that Zoom simply didn't ship for this platform/language. Zoom provides **no official Rust bindings** at all, and this SDK's raw C++ classes (vtables, not a plain C ABI) are notably harder to bind from Rust than from C++/CLI, which Microsoft built specifically to bridge native C++ classes into managed code. Realistically, Rust would mean writing our own FFI layer from scratch — more work than extending the wrapper we already have, not less. The app itself (a WinForms shell doing occasional API calls) isn't memory/CPU heavy regardless of language; tonight's "too heavy" complaints were about Docker/Python/WSL2, which a native Rust exe wouldn't need either, but neither does our current native C# exe.

## Decided architecture: C# + Rust hybrid, moved to D:\Attentio
- **C# (`AttentioBot/`)** keeps all Zoom SDK interop — proven, debugged, and C++/CLI is genuinely the right tool for bridging the SDK's native C++ vtable classes.
- **Rust (`attentio_vision/`)**, compiled as a `cdylib` (plain C ABI), takes the new work: YOLO face/expression detection, image compositing into the final grid, and the Gemini API call. Called from C# via P/Invoke, same process, no IPC.
- Project renamed/rebranded from `ZoomBotTest` to **Attentio** everywhere (namespace, assembly name, window title) and moved from `C:\Users\acer\Downloads\Bot_Test\ZoomBotTest\` to `D:\Attentio\`.

## Hybrid boundary: proven working tonight
Added a minimal `RustInterop.cs` + a "Test Rust" button in `MainForm.cs` that calls two trivial exported functions (`attentio_ping`, `attentio_version`) in `attentio_vision.dll`. Confirmed working end-to-end: `Rust OK: ping(41)=42, attentio_vision 0.1.0 (rust)`.

**Important gotcha hit and fixed — static-link the CRT.** The first build of `attentio_vision.dll` failed to load from the C# app with `DllNotFoundException: ... HRESULT 0x8007007E` (`ERROR_MOD_NOT_FOUND`), even though the file existed, had the correct x64 bitness, and loaded fine via `rundll32`. Root cause: by default, Rust's `*-pc-windows-msvc` target **dynamically** links the Visual C++ runtime (`vcruntime140.dll`, `ucrtbase.dll`), which exist on a dev machine with Visual Studio but are **not guaranteed on a teacher's bare Windows PC**. Fixed by statically linking the CRT via `attentio_vision/.cargo/config.toml`:
```toml
[target.x86_64-pc-windows-msvc]
rustflags = ["-C", "target-feature=+crt-static"]
```
After `cargo clean && cargo build --release`, the DLL (now ~196KB vs ~100KB) loads with zero external dependencies. **This is required, not optional** — it's the difference between "works on my machine" and "works on a teacher's machine with nothing installed," which is the whole point of Attentio being a zero-setup installer. Keep `.cargo/config.toml` in the repo; it won't get created automatically and is easy to lose track of since it's a dotfolder.

## CHECKPOINT REACHED: full capture → YOLO → crop/exclude → composite pipeline working end-to-end
This is the "save game" milestone. As of tonight, clicking **Capture** then **Run Vision** on a real
live Zoom meeting produces a real composite grid from real YOLO detections. Full path to get here:

**YOLO model converted and wired into Rust:**
- User's uploaded `best_yolov8m_face_expr_resplit.pt` exported to ONNX (`imgsz=640, dynamic=False, simplify=True, opset=12`), verified via onnxruntime dummy inference: input `images [1,3,640,640]`, output `output0 [1,12,8400]`.
- Important finding: the model's actual 8 classes are `{0: Boredom, 1: Confusion, 2: Engaged, 3: Frustration, 4: Sleepy, 5: Yawning, 6: face, 7: fake face}` — it does direct expression classification per detection, not just face/no-face. **Decision: still only use YOLO for detect+crop+exclude**, ignore its own expression output — Gemini classification on the composite is the assignment's actual required deliverable.
- `attentio_vision` uses `tract-onnx` (pure-Rust inference), not the `ort` crate, specifically so the shipped `.dll` needs no separate `onnxruntime.dll` on the teacher's machine — same zero-dependency goal as the crt-static fix above.
- `vision.rs` implements the full postprocess from scratch: letterbox resize to 640×640, confidence threshold 0.35, class-agnostic NMS (IoU 0.45 — class-agnostic because overlapping boxes of different expression classes are usually the same face), crop with 20% margin (extra margin on the bottom specifically to keep Zoom's on-screen name label in the crop), excludes the `fake face` class, composites all accepted crops into one grid.
- FFI boundary (`attentio_run_pipeline`) wrapped in `catch_unwind` so a Rust panic returns `{"error": "..."}` instead of crashing the whole app — `profile.release` deliberately does NOT set `panic = "abort"`, which would defeat this.

**Capture strategy changed from gallery-page screenshots to pin-per-participant** (per explicit decision — gallery view kept returning `SDKERR_WRONG_USAGE` on `SwitchToVideoWall()`, never root-caused, and pin-per-participant is more precise anyway):
- Uses `GetParticipantsList()` + `GetUserByUserID()` to enumerate real participants, and real SDK metadata (`IsHost()`, `IsMySelf()`) to exclude the teacher and the bot itself — no fragile name/image matching.
- `PinVideoToFirstView(uid)` / `UnPinVideoFromFirstView(uid)` shows one participant at a time in the bot's own window; screenshots each individually to `captures/student_{uid}_{name}.png`.
- `btnClearCaptures` added to wipe `captures/` for a clean re-test.

**Two separate rendering bugs found and fixed, both around the same root cause (Zoom's GPU swap-chain rendering pausing):**
1. Screenshots came back **solid black** whenever the window was hidden (`ShowWindow(SW_HIDE)`), off-screen, or merely occluded by another window in the background — Zoom's DirectX-based rendering pauses on occlusion (a DWM/DXGI optimization), and `PrintWindow` (even with `PW_RENDERFULLCONTENT`) can't force a repaint of a paused swap-chain. Partial fix: `SetForegroundWindow` + `BringWindowToTop` before each capture.
2. Even then, the newly-pinned participant's video tile specifically came back **solid white**, then **solid black** again after switching to `CopyFromScreen` — root cause: the window was still sitting at its off-screen hiding coordinates (`-32000,-32000`) when we forced it to foreground. Being "foreground" doesn't matter if the window isn't within real monitor bounds; the swap-chain still won't present frames. **Final fix:** `SetWindowPos` to `(0,0)` (a real on-screen position) *before* `SetForegroundWindow`, capture via `Graphics.CopyFromScreen` (not `PrintWindow` — more reliable for GPU-composited child surfaces), then move back off-screen afterward. The window now visibly flashes on-screen for a fraction of a second per student during Capture — an accepted tradeoff since fully hidden/off-screen breaks rendering entirely.
- A debug participant-dump (`MessageBox` listing every `uid`/`IsHost`/`IsMySelf`/`IsVideoOn`) was added right before the pin loop and was key to confirming ground truth (real camera-on state) instead of guessing from screenshots of the wrong window.

## CHECKPOINT REACHED: visible-flash problem solved via Virtual Display Driver
Moved to `D:\AttentioV2` (same codebase, fresh folder). The remaining
problem from the previous checkpoint - the Zoom window briefly flashing
onto the teacher's real screen during each Capture - is now solved, not
just worked around.

**Root cause, fully confirmed by testing (not guessed):** Zoom's GPU
swap-chain rendering pauses whenever the meeting window is hidden,
off-screen, or merely occluded - it needs to be genuinely unoccluded
within SOME monitor's real bounds to keep producing frames at all
(confirmed: all three conditions produced solid black/white captures).
Separately confirmed: true OS foreground focus (`SetForegroundWindow`) is
NOT required for this - topmost z-order + `SWP_NOACTIVATE` (no focus
steal) is enough on its own.

**Fix:** installed the Virtual Display Driver
(github.com/VirtualDrivers/Virtual-Display-Driver - 10.4k stars,
SignPath-signed, installed via `winget install
--id=VirtualDrivers.Virtual-Display-Driver -e`, then enabled/installed
through its "VDD Control" app). Windows Display Settings set to **Extend**
(not Duplicate) these displays - Duplicate just mirrors monitor 1's
content and defeats the whole point.

`MainForm.cs` now has `GetVirtualMonitorBounds()` (first non-primary
`Screen`) and `ParkMeetingWindow()` (topmost + `SWP_NOACTIVATE` on that
monitor). The Zoom window is parked there once, right after join
(`HideMeetingWindow`), and `CapturePerStudent` just re-confirms it's still
there before each pin/screenshot loop - no more moving the window
on-screen/off-screen around every Capture click, no more
`SetForegroundWindow`/`BringWindowToTop`, no more visible flash on the
teacher's actual screen at all. Falls back to the old brief
on-screen-flash + real foreground behavior automatically if no virtual
monitor is attached (e.g. VDD not installed on a given machine), so the
app degrades gracefully instead of silently capturing black frames.

**Gotcha hit twice today, worth flagging for next session:** editing
`MainForm.cs`/`Settings.cs` on disk while the files were open in Visual
Studio got silently reverted back to VS's stale in-memory copy at least
once, costing real debugging time (a fallback method existed in
`Settings.cs` but was never actually being called from `MainForm.cs`,
despite having been wired up and committed earlier). **Close the file in
VS before an external tool/process edits it on disk**, or expect this to
happen again.

**Also fixed in passing:** `zoom_app.env` must sit next to the **compiled
exe** (`bin\x64\Debug\net48\`), not the project source folder -
`AppDomain.CurrentDomain.BaseDirectory` resolves to the former. And
Windows Explorer's default "hide known extensions" setting can silently
turn a rename into `zoom_app.env.txt` instead of `zoom_app.env` - turn on
"File name extensions" in Explorer's View menu when this matters.

## Next phase (not started yet)
1. Visually verify crop margins/quality on real per-student (not gallery) framing — may need retuning since the model's margin assumptions were based on wide multi-face gallery shots
2. Wire up real student names instead of the `user{uid}` placeholder — `IUserInfoDotNetWrap.GetUserName()` didn't compile against the referenced `zoom_sdk_dotnet_wrap.dll` despite being declared in the SDK's own header; still unresolved, needs checking via Visual Studio IntelliSense/F12 on the actual referenced assembly
3. Single Gemini API call from Rust on the composite grid for expression classification
4. Return results to C# and build the teacher-facing aggregated-results UI (per-slide, class-level only — no per-student identification ever surfaced)
