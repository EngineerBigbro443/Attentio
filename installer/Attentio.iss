; Inno Setup script for Attentio - build with:  iscc Attentio.iss
; (Inno Setup 6: https://jrsoftware.org/isdl.php)
;
; Produces installer\Output\AttentioSetup-<version>.exe, a single file you
; can hand over on a USB stick or attach to a GitHub Release.
;
; What this does NOT do, and cannot:
;   * Install the Virtual Display Driver. That is a signed kernel driver
;     from a third party with its own installer; Attentio only switches an
;     already-installed one on and off. It is listed as a prerequisite on
;     the info page below.
;   * Ship zoom_app.env. That file holds live Zoom SDK and Gemini
;     credentials, and an installer is a thing you hand to other people -
;     baking keys into it gives them away. Only the .example template is
;     installed, and the first run explains what to fill in.
;   * Install .NET. Attentio targets .NET Framework 4.8, which is part of
;     Windows 10 1903 and later and all of Windows 11. Nothing to do.

#define AppName       "Attentio"
#define AppVersion    "1.0.0"
#define AppPublisher  "Attentio"
#define AppExeName    "Attentio.exe"

; Point this at the build output being packaged. Defaults to Debug, which
; is what exists today; build-installer.bat overrides it with Release via
; /DSourceDir, hence the guard - redefining a symbol is a hard error.
#ifndef SourceDir
  #define SourceDir "..\AttentioBot\bin\x64\Debug\net48"
#endif

; --- Optional: chain the virtual display driver's own installer -------
; Drop it in vendor\ and set these two. Everything below is guarded, so
; the script still compiles with the folder empty - it just leaves the
; driver out, exactly as before.
;
; Why the vendor's installer rather than doing it here: an Indirect
; Display Driver has no hardware to enumerate, so staging the .inf with
; pnputil leaves no device behind. A root device node has to be created
; too (devcon or nefconw), and the driver certificate has to be trusted
; first. The vendor already solved that and tested it.
; The driver has no installer of its own - it is a zip of an .inf, a
; certificate and nefconw.exe - so vendor\vdd\install-vdd.ps1 performs
; the same three steps the manual route does. Unpack that zip into
; vendor\vdd\ alongside the script and it gets bundled automatically.
;
; Guarded on the .inf rather than on the script: the script is committed,
; the driver files are not, and a folder holding only the script would
; otherwise build a setup that runs it and fails.
#define VddFolder "vendor\vdd"

; FindFirst hands back a search handle, not a name - test it for truth and
; close it, rather than comparing it to a string.
#define VddFind FindFirst(AddBackslash(SourcePath) + VddFolder + "\*.inf", 0)
#if VddFind
  #define HaveVdd
  #pragma message "Found " + FindGetFileName(VddFind) + " - bundling the display driver step."
  #expr FindClose(VddFind)
#else
  #pragma message "NO .inf IN " + VddFolder + " - building WITHOUT the display driver step."
#endif

[Setup]
AppId={{8F3A6C21-4D7B-4E52-9A6E-5B1C0D9E7A42}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
OutputDir=Output
OutputBaseFilename=AttentioSetup-{#AppVersion}
SetupIconFile=..\AttentioBot\attentio.ico
UninstallDisplayIcon={app}\{#AppExeName}
; Attentio itself requires administrator (it switches a display device on
; and off in Device Manager), and it writes its session log beside the exe,
; so it has to land somewhere the elevated app can write.
PrivilegesRequired=admin
; The Zoom SDK is x64 only. Which spelling is valid depends on the
; compiler: "x64compatible" needs 6.3 or newer, and plain "x64" was
; deprecated in 6.3 - so ask the preprocessor which one it is rather than
; betting on the installed version.
#if VER >= EncodeVer(6,3,0,0)
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#else
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
#endif
; ~440 MB of payload, most of it the Zoom SDK and the ONNX model. LZMA2
; with a large dictionary is worth the extra minutes here.
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableProgramGroupPage=yes
InfoBeforeFile=BeforeInstall.txt

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
#ifdef HaveVdd
; Offered rather than forced: a machine that already has a virtual display
; - or a real second monitor - does not need it, and installing a driver
; should always be something the person can decline.
Name: "vdd"; Description: "Install the virtual display driver (recommended)"; GroupDescription: "Prerequisites:"
#endif

[Files]
; Everything in the build output, minus the things that must not ship:
; real credentials, debug symbols, this machine's saved sessions and log,
; and any student captures left on disk.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; \
    Excludes: "zoom_app.env,*.pdb,attentio_log.txt,attentio_sessions.json,attentio_sessions.json.bak,attentio_app_settings.json,attentio_report_*.html,\captures,\captures\*,\captures_test1,\captures_test1\*,\captures_test2,\captures_test2\*"

#ifdef HaveVdd
[Files]
; Unpacked to a temp folder, used, then removed - the driver is not part
; of the installed app, just something setup runs on the way past.
Source: "{#VddFolder}\*"; DestDir: "{tmp}\vdd"; \
    Flags: recursesubdirs createallsubdirs deleteafterinstall; Tasks: vdd
#endif

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
#ifdef HaveVdd
; Before Attentio starts, so the display is already there the first time
; the Settings screen looks for one. Setup is already elevated, so the
; driver installer inherits that and raises no second UAC prompt.
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
    Parameters: "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{tmp}\vdd\install-vdd.ps1"""; \
    StatusMsg: "Installing the virtual display driver..."; \
    Tasks: vdd; Flags: waituntilterminated runhidden
#endif

; Open the install folder so the credentials file can be filled in before
; the first launch - Attentio cannot join a meeting without it.
Filename: "{win}\explorer.exe"; Parameters: """{app}"""; \
    Description: "Open the install folder to set up zoom_app.env"; \
    Flags: postinstall nowait skipifsilent
Filename: "{app}\{#AppExeName}"; Description: "Start {#AppName}"; \
    Flags: postinstall nowait skipifsilent unchecked

[UninstallDelete]
; Student face screenshots are deleted by the app itself on every close and
; every launch, but if it was force-quit and never reopened they could still
; be sitting here at uninstall time. Do not leave them on the machine.
Type: filesandordirs; Name: "{app}\captures"
Type: filesandordirs; Name: "{app}\captures_test1"
Type: filesandordirs; Name: "{app}\captures_test2"
; Generated at runtime, so not tracked by the installer's own file list.
Type: files; Name: "{app}\attentio_log.txt"
Type: files; Name: "{app}\attentio_sessions.json"
Type: files; Name: "{app}\attentio_sessions.json.bak"
Type: files; Name: "{app}\attentio_app_settings.json"
Type: files; Name: "{app}\attentio_report_*.html"
Type: files; Name: "{app}\zoom_app.env"
Type: dirifempty; Name: "{app}"
