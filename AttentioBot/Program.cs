using System;
using System.Windows.Forms;

namespace Attentio
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // Before any window exists, so Attentio's taskbar button is
            // created under Attentio's own identity rather than inheriting
            // whatever the in-process Zoom SDK sets later.
            TaskbarIdentity.ApplyToProcess();

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
