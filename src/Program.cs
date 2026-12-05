using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace YukonRPLauncher
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main()
        {
            DiagnosticReporter.Initialize(null, null);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (sender, args) =>
                DiagnosticReporter.ReportBlocking("launcher", "launcher_crash", "Лаунчер крашнувся",
                    "UI thread exception:\n" + args.Exception, null);
            AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                DiagnosticReporter.ReportBlocking("launcher", "launcher_crash", "Лаунчер крашнувся",
                    "Unhandled exception; terminating=" + args.IsTerminating + "\n" + args.ExceptionObject, null);
            TaskScheduler.UnobservedTaskException += (sender, args) =>
            {
                DiagnosticReporter.ReportAsync("launcher", "unobserved_task_exception", "Помилка фонового завдання лаунчера",
                    args.Exception.ToString(), null);
                args.SetObserved();
            };
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new LauncherForm());
        }
    }
}
