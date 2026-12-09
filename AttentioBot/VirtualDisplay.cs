// Enabling / disabling the Virtual Display Driver from inside Attentio,
// instead of making the teacher open Device Manager or VDD Control.
//
// The project uses github.com/VirtualDrivers/Virtual-Display-Driver (see
// PROJECT_NOTES) - a root-enumerated device that appears under "Display
// adapters". Windows has no user-mode API for enabling or disabling a
// device, so this drives the PnpDevice PowerShell cmdlets, which is what
// Device Manager does underneath.
//
// Two things to know:
//   * QUERYING is unprivileged. TOGGLING requires administrator rights -
//     that's a Windows rule, not a choice this app makes. If Attentio
//     isn't already elevated, the toggle re-launches itself through UAC,
//     so the teacher sees a consent prompt.
//   * Nothing here will touch a device the teacher hasn't picked, and the
//     picker only ever offers devices that look like virtual displays, so
//     a real GPU can't be disabled by accident.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;

namespace Attentio
{
    /// One device from the Display adapters class.
    public sealed class DisplayDevice
    {
        public string Name { get; set; }
        public string InstanceId { get; set; }
        /// Win32_PnPEntity.ConfigManagerErrorCode. 22 is CM_PROB_DISABLED.
        public int ErrorCode { get; set; }

        public bool IsDisabled { get { return ErrorCode == 22; } }

        public string StatusText()
        {
            if (ErrorCode == 0) return Loc.T("Enabled", "Nyala");
            if (ErrorCode == 22) return Loc.T("Disabled", "Mati");
            return Loc.T("Problem ", "Masalah ") + ErrorCode;
        }

        public override string ToString()
        {
            return string.IsNullOrEmpty(Name) ? InstanceId : Name;
        }
    }

    internal static class VirtualDisplay
    {
        // --- Display mode -------------------------------------------------
        // Two different things get called "the virtual display's
        // resolution", and only the second one is settable from here:
        //
        //   * Which modes the virtual monitor ADVERTISES. That comes from
        //     the driver's own vdd_settings.xml (C:\VirtualDisplayDriver\),
        //     and changing it needs the device restarted - which
        //     SetEnabled below already does, off then on.
        //   * Which of those modes Windows is CURRENTLY USING. That is
        //     ChangeDisplaySettingsEx, at runtime, no restart.
        //
        // Attentio cares because it parks the Zoom window on this display
        // and screenshots it: at 800x600 every student tile is small, and
        // the detector gets a worse image than it needs.

        private const int ENUM_CURRENT_SETTINGS = -1;
        private const int DM_PELSWIDTH = 0x00080000;
        private const int DM_PELSHEIGHT = 0x00100000;
        private const int DM_DISPLAYFREQUENCY = 0x00400000;
        private const int CDS_UPDATEREGISTRY = 0x00000001;
        private const int CDS_TEST = 0x00000002;
        private const int DISP_CHANGE_SUCCESSFUL = 0;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int ChangeDisplaySettingsEx(
            string deviceName, ref DEVMODE devMode, IntPtr hwnd, int flags, IntPtr lParam);

        private static DEVMODE NewDevMode()
        {
            var mode = new DEVMODE();
            mode.dmDeviceName = new string('\0', 32);
            mode.dmFormName = new string('\0', 32);
            mode.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));
            return mode;
        }

        /// The mode a display is in right now, or null if it can't be read.
        public static Size? CurrentResolution(string gdiDeviceName)
        {
            var mode = NewDevMode();
            if (!EnumDisplaySettings(gdiDeviceName, ENUM_CURRENT_SETTINGS, ref mode)) return null;
            return new Size(mode.dmPelsWidth, mode.dmPelsHeight);
        }

        /// Puts a display into width x height, picking the highest refresh
        /// rate that mode is offered at. Returns true if the display ends
        /// up at that size - including when it was already there, which is
        /// the usual case and costs one API call.
        ///
        /// gdiDeviceName is the GDI name (\\.\DISPLAY2), i.e.
        /// Screen.DeviceName - not the PnP instance id used elsewhere in
        /// this class.
        public static bool TrySetResolution(string gdiDeviceName, int width, int height, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(gdiDeviceName)) { error = "No display name."; return false; }

            try
            {
                var current = NewDevMode();
                if (!EnumDisplaySettings(gdiDeviceName, ENUM_CURRENT_SETTINGS, ref current))
                {
                    error = "Couldn't read the display's current mode.";
                    return false;
                }
                if (current.dmPelsWidth == width && current.dmPelsHeight == height) return true;

                // Only offer the driver a mode it actually advertises -
                // ChangeDisplaySettingsEx will take an unsupported one and
                // fail in less obvious ways.
                int bestRefresh = -1;
                var candidate = NewDevMode();
                for (int i = 0; EnumDisplaySettings(gdiDeviceName, i, ref candidate); i++)
                {
                    if (candidate.dmPelsWidth != width || candidate.dmPelsHeight != height) continue;
                    if (candidate.dmDisplayFrequency > bestRefresh) bestRefresh = candidate.dmDisplayFrequency;
                    candidate = NewDevMode();
                }
                if (bestRefresh < 0)
                {
                    error = string.Format(
                        "This display doesn't offer {0}x{1}. For the Virtual Display Driver, add it to " +
                        "vdd_settings.xml (C:\\VirtualDisplayDriver\\) and switch the device off and on again.",
                        width, height);
                    return false;
                }

                var target = NewDevMode();
                target.dmPelsWidth = width;
                target.dmPelsHeight = height;
                target.dmDisplayFrequency = bestRefresh;
                target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;

                int test = ChangeDisplaySettingsEx(gdiDeviceName, ref target, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
                if (test != DISP_CHANGE_SUCCESSFUL)
                {
                    error = "The display refused that mode (code " + test + ").";
                    return false;
                }

                int applied = ChangeDisplaySettingsEx(
                    gdiDeviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
                if (applied != DISP_CHANGE_SUCCESSFUL)
                {
                    error = "Couldn't apply that mode (code " + applied + ").";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// Names/IDs used by the common virtual display drivers. The picker
        /// filters on these so a real adapter is never on offer.
        private static readonly string[] Signatures =
        {
            "mttvdd", "virtual display", "virtualdisplay", "iddsample",
            "idd sample", "usbmmidd", "parsec", "dummy display", "amyuni",
        };

        public static bool IsElevated()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        /// Every device under the Display class, enabled or not. Needs no
        /// special rights.
        public static List<DisplayDevice> ListDisplayDevices(out string error)
        {
            error = null;
            var found = new List<DisplayDevice>();

            const string script =
                "ConvertTo-Json -Compress -InputObject @(Get-CimInstance Win32_PnPEntity " +
                "-Filter \"PNPClass='Display'\" | Select-Object Name,DeviceID,ConfigManagerErrorCode)";

            string output;
            if (!RunPowerShell(script, false, out output, out error)) return found;
            if (string.IsNullOrWhiteSpace(output)) return found;

            try
            {
                var serializer = new JavaScriptSerializer();
                var rows = serializer.Deserialize<List<Dictionary<string, object>>>(output);
                if (rows == null) return found;
                foreach (var row in rows)
                {
                    object name, id, code;
                    row.TryGetValue("Name", out name);
                    row.TryGetValue("DeviceID", out id);
                    row.TryGetValue("ConfigManagerErrorCode", out code);
                    if (id == null) continue;

                    int errorCode = 0;
                    if (code != null) int.TryParse(Convert.ToString(code), out errorCode);

                    found.Add(new DisplayDevice
                    {
                        Name = name == null ? "" : Convert.ToString(name),
                        InstanceId = Convert.ToString(id),
                        ErrorCode = errorCode,
                    });
                }
            }
            catch (Exception ex)
            {
                error = Loc.T("Couldn't read the device list: ", "Gagal membaca daftar perangkat: ") + ex.Message;
            }
            return found;
        }

        /// Just the ones that look like a virtual display driver.
        public static List<DisplayDevice> ListVirtualDisplays(out string error)
        {
            var all = ListDisplayDevices(out error);
            var matches = new List<DisplayDevice>();
            foreach (var device in all)
            {
                string haystack = ((device.Name ?? "") + " " + (device.InstanceId ?? "")).ToLowerInvariant();
                foreach (string signature in Signatures)
                {
                    if (haystack.IndexOf(signature, StringComparison.Ordinal) < 0) continue;
                    matches.Add(device);
                    break;
                }
            }
            return matches;
        }

        public static DisplayDevice FindByInstanceId(string instanceId)
        {
            if (string.IsNullOrEmpty(instanceId)) return null;
            string ignored;
            foreach (var device in ListDisplayDevices(out ignored))
            {
                if (string.Equals(device.InstanceId, instanceId, StringComparison.OrdinalIgnoreCase))
                    return device;
            }
            return null;
        }

        /// Enables or disables the device, then re-reads it to confirm -
        /// an elevated run can't hand back its own output, and a UAC prompt
        /// the teacher dismisses looks identical to success otherwise.
        public static bool SetEnabled(string instanceId, bool enable, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(instanceId))
            {
                error = Loc.T("No virtual display selected.", "Belum ada layar virtual yang dipilih.");
                return false;
            }

            string quoted = instanceId.Replace("'", "''");
            string cmdlet = enable ? "Enable-PnpDevice" : "Disable-PnpDevice";
            string script = cmdlet + " -InstanceId '" + quoted + "' -Confirm:$false -ErrorAction Stop";

            string output;
            if (!RunPowerShell(script, !IsElevated(), out output, out error))
            {
                if (string.IsNullOrEmpty(error))
                {
                    error = enable
                        ? Loc.T("Windows refused to enable the display.",
                                "Windows menolak menyalakan layarnya.")
                        : Loc.T("Windows refused to disable the display.",
                                "Windows menolak mematikan layarnya.");
                }
                return false;
            }

            // Windows takes a moment to settle the device state.
            System.Threading.Thread.Sleep(600);

            var after = FindByInstanceId(instanceId);
            if (after == null)
            {
                error = Loc.T("The device disappeared from the list after the change.",
                        "Perangkatnya hilang dari daftar setelah diubah.");
                return false;
            }
            bool nowEnabled = !after.IsDisabled;
            if (nowEnabled == enable) return true;

            error = enable
                ? "The display is still disabled (" + after.StatusText() + ")."
                : "The display is still enabled.";
            return false;
        }

        /// Runs a PowerShell snippet. `elevate` re-launches through UAC,
        /// which means the output can't be captured - only the exit code -
        /// so callers verify the result separately.
        private static bool RunPowerShell(string script, bool elevate, out string output, out string error)
        {
            output = null;
            error = null;

            string scriptFile = null;
            try
            {
                var psi = new ProcessStartInfo { FileName = "powershell.exe" };

                if (elevate)
                {
                    // Through a temp script, so quoting survives the trip
                    // out to ShellExecute and back.
                    scriptFile = Path.Combine(Path.GetTempPath(), "attentio_vdd_" + Guid.NewGuid().ToString("N") + ".ps1");
                    File.WriteAllText(scriptFile, script, new UTF8Encoding(false));
                    psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptFile + "\"";
                    psi.UseShellExecute = true;
                    psi.Verb = "runas";
                    psi.CreateNoWindow = true;
                    psi.WindowStyle = ProcessWindowStyle.Hidden;
                }
                else
                {
                    psi.Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" +
                                    script.Replace("\"", "\\\"") + "\"";
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    psi.CreateNoWindow = true;
                }

                using (var process = Process.Start(psi))
                {
                    if (process == null)
                    {
                        error = Loc.T("Couldn't start PowerShell.", "Gagal menjalankan PowerShell.");
                        return false;
                    }

                    string stdErr = null;
                    if (!elevate)
                    {
                        output = process.StandardOutput.ReadToEnd();
                        stdErr = process.StandardError.ReadToEnd();
                    }

                    if (!process.WaitForExit(45000))
                    {
                        error = Loc.T("The device command timed out.", "Perintah perangkat kehabisan waktu.");
                        return false;
                    }

                    if (process.ExitCode != 0)
                    {
                        error = string.IsNullOrWhiteSpace(stdErr)
                            ? "PowerShell exited with code " + process.ExitCode + "."
                            : stdErr.Trim();
                        return false;
                    }
                }
                return true;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // ERROR_CANCELLED - the teacher dismissed the UAC prompt.
                error = Loc.T("Administrator permission was declined, so the display was left as it was.",
                        "Izin administrator ditolak, jadi layarnya dibiarkan apa adanya.");
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (scriptFile != null)
                {
                    try { File.Delete(scriptFile); } catch { /* temp file, never fatal */ }
                }
            }
        }
    }
}
