// Keeps Attentio's own windows under Attentio's taskbar button.
//
// The Zoom Meeting SDK is not a separate program - it is a DLL loaded into
// Attentio.exe, so every window it opens belongs to this process. Windows
// groups taskbar buttons by Application User Model ID, not by window, and
// the SDK sets a process-wide ID of its own during Initialize(). From that
// point the taskbar files Attentio's windows under Zoom's button: hovering
// the Zoom icon previews the Attentio window, with Attentio's title and
// icon inside someone else's entry.
//
// Setting the process ID back is not enough on its own, because the SDK
// sets its one later and whoever writes last wins. A per-window ID always
// beats the process default, so each of Attentio's own windows claims the
// identity for itself as its handle is created.
using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Attentio
{
    internal static class TaskbarIdentity
    {
        /// Any stable string with a dot works; it is an identity, not a
        /// path, and never shown to the teacher.
        public const string AppId = "Attentio.ClassroomMonitor";

        [DllImport("shell32.dll", PreserveSig = false)]
        private static extern void SetCurrentProcessExplicitAppUserModelID(
            [MarshalAs(UnmanagedType.LPWStr)] string appID);

        // PreserveSig stays on here: with it off, the trailing out
        // parameter would have to become the return value instead, and the
        // two forms cannot be mixed.
        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(
            IntPtr hwnd, ref Guid iid,
            [Out, MarshalAs(UnmanagedType.Interface)] out IPropertyStore propertyStore);

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            void GetValue(ref PropertyKey key, out PropVariant value);
            void SetValue(ref PropertyKey key, ref PropVariant value);
            void Commit();
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct PropertyKey
        {
            public Guid FormatId;
            public int PropertyId;
            public PropertyKey(Guid formatId, int propertyId)
            {
                FormatId = formatId;
                PropertyId = propertyId;
            }
        }

        // Only the string case is ever written here, so this carries just
        // enough of PROPVARIANT to hold one LPWSTR.
        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort VarType;
            private readonly ushort _reserved1;
            private readonly ushort _reserved2;
            private readonly ushort _reserved3;
            public IntPtr Value;
            private readonly IntPtr _padding;
        }

        private const ushort VT_LPWSTR = 31;

        /// PKEY_AppUserModel_ID.
        private static PropertyKey AppUserModelIdKey
        {
            get
            {
                return new PropertyKey(
                    new Guid("9f4c2855-9f79-4b39-a8d0-e1d42de1d5f3"), 5);
            }
        }

        /// Called once at startup, before any window exists.
        public static void ApplyToProcess()
        {
            try { SetCurrentProcessExplicitAppUserModelID(AppId); }
            catch { /* older shell, or the call is unavailable - cosmetic only */ }
        }

        /// Called for each of Attentio's own windows once it has a handle.
        /// Survives the SDK changing the process-wide ID afterwards.
        public static void Apply(IWin32Window window)
        {
            if (window == null || window.Handle == IntPtr.Zero) return;

            IntPtr text = IntPtr.Zero;
            try
            {
                var iid = typeof(IPropertyStore).GUID;
                IPropertyStore store;
                int hr = SHGetPropertyStoreForWindow(window.Handle, ref iid, out store);
                if (hr < 0 || store == null) return;

                try
                {
                    text = Marshal.StringToCoTaskMemUni(AppId);
                    var key = AppUserModelIdKey;
                    var value = new PropVariant { VarType = VT_LPWSTR, Value = text };
                    store.SetValue(ref key, ref value);
                    store.Commit();
                }
                finally
                {
                    Marshal.ReleaseComObject(store);
                }
            }
            catch
            {
                // Purely cosmetic - a wrong taskbar grouping is not worth
                // taking the app down for.
            }
            finally
            {
                if (text != IntPtr.Zero) Marshal.FreeCoTaskMem(text);
            }
        }
    }
}
