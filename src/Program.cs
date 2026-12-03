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

            using var mutex = new Mutex(true, AppMutexName, out bool ownsMutex);

            if (!ownsMutex)
            {
                if (startMinimized)
                {
                    // Startup launch: another instance is already running
                    return;
                }

                // User explicitly launched the exe: replace the stale/hidden background instance
                KillOtherInstances();
                ownsMutex = TryAcquire(mutex);
                if (!ownsMutex)
                {
                    MessageBox.Show("Another instance of Prompt And Dip is still running.", "Prompt And Dip", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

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
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }

        private static void KillOtherInstances()
        {
            try
            {
                using var currentProcess = Process.GetCurrentProcess();
                foreach (var p in Process.GetProcessesByName(currentProcess.ProcessName).Where(p => p.Id != currentProcess.Id))
                {
                    try
                    {
                        p.Kill();
                        p.WaitForExit(1000);
                    }
                    catch { }
                    finally
                    {
                        p.Dispose();
                    }
                }
            }
            catch { }
        }

        private static bool TryAcquire(Mutex mutex)
        {
            try
            {
                return mutex.WaitOne(TimeSpan.FromSeconds(5));
            }
            catch (AbandonedMutexException)
            {
                // The previous owner was terminated; this thread now owns the mutex.
                return true;
            }
        }
    }
}
