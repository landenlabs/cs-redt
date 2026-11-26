using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Security.Principal;
using System.Windows.Forms;

namespace nsREDT
{
    static class Program
    {
        [STAThread]
        static void Main(string[] cmdLineArgs)
        {
            // Starts with normal rights; the "As Admin" button relaunches elevated on request.
            // Never fail silently: report any unexpected exception with its stack trace.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (s, e) => ReportCrash(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (s, e) => ReportCrash(e.ExceptionObject as Exception);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new Main(cmdLineArgs));
        }

        static void ReportCrash(Exception ex)
        {
            string text = ex == null ? "Unknown error" : ex.ToString();
            Trace.WriteLine(text);
            MessageBox.Show(text, "REDT - unexpected error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        public static bool IsRunningAsAdmin()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        /// <summary>Start an elevated copy (shows the UAC prompt). Returns false if the user declined.</summary>
        public static bool RestartAsAdmin(string[] args)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(Application.ExecutablePath)
            {
                UseShellExecute = true,
                Verb = "runas",
                // Double a trailing backslash so "C:\" does not escape the closing quote.
                Arguments = string.Join(" ", args.Select(a => "\"" + (a.EndsWith("\\") ? a + "\\" : a) + "\"")),
            };
            try
            {
                Process.Start(startInfo);
                return true;
            }
            catch (Win32Exception)
            {
                return false;   // User declined elevation.
            }
        }
    }
}
