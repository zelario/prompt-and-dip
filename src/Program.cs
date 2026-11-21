using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace VSCodeFocusNotifier
{
    static class Program
    {
        private const string AppMutexName = "Local\\PromptAndDip_SingleInstanceMutex";

        [STAThread]
        static void Main(string[] args)
        {
            bool startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

            // Terminate any previous/stale instances running in background
            try
            {
                using var currentProcess = Process.GetCurrentProcess();
                var otherInstances = Process.GetProcessesByName(currentProcess.ProcessName)
                    .Where(p => p.Id != currentProcess.Id)
                    .ToList();

                if (otherInstances.Count > 0)
                {
                    if (startMinimized)
                    {
                        // Startup launch: another instance is already running
                        return;
                    }

                    // User explicitly launched the exe: replace any stale/hidden background instances
                    foreach (var p in otherInstances)
                    {
                        try
                        {
                            p.Kill();
                            p.WaitForExit(1000);
                        }
                        catch { }
                    }
                }
            }
            catch { }

            using var mutex = new Mutex(true, AppMutexName);

            try
            {
                var settings = AppSettings.Load();
                ApplicationConfiguration.Initialize();

                var mainForm = new MainForm(settings);

                if (startMinimized)
                {
                    mainForm.WindowState = FormWindowState.Minimized;
                    mainForm.ShowInTaskbar = false;
                }

                Application.Run(mainForm);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Execution error: {ex.Message}", "Prompt And Dip", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
