<p align="center">
  <img src="docs/attentio-logo.png" alt="Attentio" width="110">
</p>

<h1 align="center">Attentio</h1>

<p align="center">
  Measures how engaged a class looks during an online lecture,<br>
  without ever identifying a single student.
</p>

---

It joins a Zoom meeting as a silent participant, screenshots each student's
video tile, finds the faces, and asks a vision model how engaged the room
looks. What the lecturer sees is a board of captures over time — "Slide 03,
46% focused" — and what the app stores is nothing but those per-expression
counts.

Built as a Tugas Akhir (final-year project). Windows only.

---

## How it works

One capture cycle, start to finish:

1. **Capture** — Attentio pins each participant in turn and screenshots their
   video tile. The Zoom window is parked on a virtual display so this never
   appears over whatever the lecturer is presenting.
2. **Detect** (Rust, `attentio_vision`) — a YOLOv8 model runs over each
   screenshot through `tract-onnx`, finds the faces, drops anything the model
   calls a "fake face", and composites every accepted crop into a single grid
   image. YOLO's job stops here: it detects and crops, it does not judge
   expressions.
3. **Classify** (Gemini) — the grid goes up in one request, with a prompt
   stating the exact grid geometry and that only the first *N* tiles hold a
   face. Gemini returns **one label per tile** — focus, neutral, confused,
   bored, sleepy, yawning, or unclear — under a response schema that requires
   exactly one object per tile, so tiles and results cannot drift out of step.
4. **Record** — the per-tile labels are counted into a `label → count`
   dictionary, which becomes one card on the dashboard and one row in the
   evaluation log. The screenshots are not kept.

The C# app owns the UI, Zoom, and the session log. The Rust library owns the
vision pipeline and the Gemini call, and is reached through five `extern "C"`
functions in `RustInterop.cs`. The split exists because the model work wanted
a real image stack, and because a panic in image parsing should surface as an
error string at the FFI boundary rather than take the lecturer's app down.

## Privacy

This app points a camera-capture pipeline at a classroom, so the handling of
student imagery is deliberate rather than incidental:

- **Nothing identifies a student.** The evaluation log stores per-expression
  counts and a timestamp. There is no name, no per-student row, no face in any
  saved file. The exported report is text and numbers.
- **Screenshots are deleted on every close and every launch.** `captures\`
  holds one PNG per student while a cycle runs, and `captures\vision_output\`
  holds the cropped-face grid. Both are removed when Attentio exits, and again
  when it next starts — so a crash or a force-quit cannot leave them behind.
  The uninstaller removes them too.
- **The lecturer and the bot are excluded** from capture using Zoom's own
  participant metadata, not by guessing from the image.
- This is a normal delete, not a secure wipe. Until overwritten, the bytes
  remain recoverable with forensic tooling.

## Requirements

- Windows 10 (1903 or later) or Windows 11, 64-bit
- .NET Framework 4.8 — already part of those Windows versions
- A Zoom Meeting SDK app (key + secret) from marketplace.zoom.us
- A Gemini API key
- A virtual display driver — optional but recommended; without one the Zoom
  window briefly flashes on the main monitor during each capture

Attentio requests administrator rights at launch. Windows only lets an
administrator switch a display device on or off, which is how the virtual
display is managed.

---

## Install (the easy way)

Grab `AttentioSetup-x.y.z.exe` from the Releases page. It installs the app and
offers to install the virtual display driver.

Then copy `zoom_app.env.example` to `zoom_app.env` in the install folder and
fill in the three values. Credentials are deliberately not bundled.

## Build from source

The repository holds the source only. Three things are too large or not ours
to redistribute, and have to be fetched once:

### 1. Zoom Meeting SDK

Download the **Windows** Meeting SDK from marketplace.zoom.us, then:

- Build `zoom_sdk_c_sharp_wrap.sln` from the SDK as **Release|x64** — not
  Win32 — and copy the resulting `zoom_sdk_dotnet_wrap.dll` to `AttentioBot\`.
  It needs the VS2019 (v142) C++ build tools installed as a component.
- Copy the SDK's native modules (`Cmmlib.dll`, `ZoomProxy.dll`, the `.pcm`
  files, and the rest) into `AttentioBot\native\`. The project flattens that
  folder into the build output, because the SDK requires its siblings next to
  the exe or `Initialize()` fails with `SDKERR_MODULE_LOAD_FAILED`.

### 2. The vision library

```
cd attentio_vision
cargo build --release
```

`AttentioBot\Attentio.csproj` copies `target\release\attentio_vision.dll`
into the build output automatically.

Do not delete `attentio_vision\.cargo\config.toml`. It statically links the
CRT, without which the DLL loads on a development machine and fails with
`DllNotFoundException` (0x8007007E) on a clean one.

### 3. The model

`best_yolov8m_face_expr_resplit.onnx` (103 MB) is attached to the Releases
page — it is over GitHub's 100 MB per-file limit, so it cannot live in the
repository. Put it in `AttentioBot\models\`.

### 4. Credentials

Copy `AttentioBot\zoom_app.env.example` to `zoom_app.env` and fill in
`ZOOM_SDK_KEY`, `ZOOM_SDK_SECRET` and `GEMINI_API_KEY`. That file is
gitignored and must stay that way.

### 5. Build

Open `AttentioBot\Attentio.csproj` in Visual Studio **started as
administrator** — the app's manifest requests elevation, and a non-elevated
Visual Studio cannot launch it with F5 — and build x64.

## Build the installer

Install [Inno Setup 6+](https://jrsoftware.org/isdl.php), then compile
`installer\Attentio.iss`.

To bundle the virtual display driver, put its files in
`installer\vendor\vdd\` next to `install-vdd.ps1` — the `.inf`, `.cat`,
`.dll`, `vdd_settings.xml` and `devcon.exe`. The compiler prints whether it
found them. With the folder empty it builds a working installer without the
driver step.

---

## Using it

**Evaluation log** is the home screen. Add a class, and it becomes the session
captures are filed under.

**Meeting board** shows the captures for the current class. From an empty
board, *Join Zoom* opens the join form; once in a meeting, *Start Capture*
minimises Attentio to a small always-on-top widget with a play button. Each
press runs one capture → detect → classify cycle and adds a card.

**If Zoom drops** — a crash, a lost network, a host ending the meeting — the
board keeps the captures and offers *Rejoin Zoom*. The session is already
saved. Reopening a saved class from the log offers *Continue class*, which
picks it back up and carries on numbering where it left off.

**Settings** covers the Gemini model, the virtual display, theme
(light/dark) and language (English/Indonesia).

## Project layout

```
AttentioBot\          C# WinForms app (.NET Framework 4.8, x64)
  MainForm.cs           screens, Zoom SDK, capture pipeline
  DashboardPanel.cs     meeting board, slide cards, detail panel
  EvaluationLogPanel.cs saved sessions
  SettingsForm.cs       settings screen
  Theme.cs              one palette, light and dark
  Localization.cs       English / Indonesia
  VirtualDisplay.cs     enumerate and toggle display devices
  RustInterop.cs        the only P/Invoke surface
  native\               Zoom SDK native modules (not in the repo)
  models\               the ONNX model (not in the repo)
attentio_vision\      Rust cdylib: YOLO detect, crop, composite, Gemini
installer\            Inno Setup script and the driver install script
```

## Known limitations

Stated plainly, because they are visible in the UI:

- **Export produces HTML, not PDF.**
- **Face-detection sensitivity is fixed** at 0.35, hardcoded in the vision
  pipeline. The Settings screen shows it, disabled, rather than pretending it
  is adjustable.
- **Student names are placeholders.** `IUserInfoDotNetWrap.GetUserName()` did
  not compile against the referenced SDK assembly, so capture filenames use
  the numeric user id. Nothing in the UI surfaces them, so this affects only
  the temporary files.
- **Without a virtual display, the Zoom window flashes** on the main monitor
  for a fraction of a second per student. Zoom's video rendering pauses when
  its window is hidden or off-screen, so the window has to be somewhere real.
- **Scrollbars and message boxes stay light in dark mode** — Windows draws
  those, and WinForms cannot theme them without owner-drawing them.
- **Runtime data lives beside the exe**, which under Program Files means
  editing `zoom_app.env` needs an elevated editor.

## Third party

- Zoom Meeting SDK for Windows — Zoom Video Communications
- [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver) — MikeTheTech
- `tract-onnx`, `image`, `reqwest`, `serde` — Rust crates
- Google Gemini API
