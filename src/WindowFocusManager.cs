using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace VSCodeFocusNotifier
{
    public class TargetWindowInfo
    {
        public IntPtr Handle { get; set; }
        public int ProcessId { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string ClassName { get; set; } = string.Empty;
        public bool IsMinimized { get; set; }
    }

    public static class WindowFocusManager
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern IntPtr OpenDesktop(string lpszDesktop, uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool EnumDesktopWindows(IntPtr hDesktop, EnumWindowsProc lpfn, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool OpenIcon(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool SwitchToThisWindow(IntPtr hWnd, bool fUnknown);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const int SW_MAXIMIZE = 3;
        private const int SW_MINIMIZE = 6;
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;
        private const byte VK_MENU = 0x12; // ALT key
        private const uint KEYEVENTF_KEYUP = 0x0002;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_SHOWWINDOW = 0x0040;

        /// <summary>
        /// Finds all main windows for VS Code, including MINIMIZED windows, across interactive desktop.
        /// </summary>
        public static List<TargetWindowInfo> FindTargetWindows()
        {
            var results = new List<TargetWindowInfo>();

            EnumWindowsProc callback = (hWnd, lParam) =>
            {
                bool isMinimized = IsIconic(hWnd);

                var sbTitle = new StringBuilder(512);
                GetWindowText(hWnd, sbTitle, 512);
                string title = sbTitle.ToString().Trim();
                if (string.IsNullOrEmpty(title)) return true;

                var sbClass = new StringBuilder(256);
                GetClassName(hWnd, sbClass, 256);
                string className = sbClass.ToString();

                uint pid = 0;
                GetWindowThreadProcessId(hWnd, out pid);
                if (pid == 0) return true;

                string procName = string.Empty;
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName.ToLowerInvariant();
                }
                catch
                {
                    return true;
                }

                bool isMatch = false;

                // Match VS Code process or title
                if (procName == "code" || procName == "code - insiders" || procName == "vscodium")
                {
                    if (className == "Chrome_WidgetWin_1" || title.Contains("Visual Studio Code"))
                    {
                        isMatch = true;
                    }
                }
                else if (title.Contains("Visual Studio Code"))
                {
                    isMatch = true;
                }

                if (isMatch)
                {
                    results.Add(new TargetWindowInfo
                    {
                        Handle = hWnd,
                        ProcessId = (int)pid,
                        ProcessName = procName,
                        Title = title,
                        ClassName = className,
                        IsMinimized = isMinimized
                    });
                }

                return true;
            };

            // First try EnumDesktopWindows on interactive "Default" desktop
            IntPtr hDesktop = OpenDesktop("Default", 0, false, 0x01FF);
            if (hDesktop != IntPtr.Zero)
            {
                try
                {
                    EnumDesktopWindows(hDesktop, callback, IntPtr.Zero);
                }
                finally
                {
                    CloseDesktop(hDesktop);
                }
            }

            // Fallback to standard EnumWindows if desktop enumeration returned nothing
            if (results.Count == 0)
            {
                EnumWindows(callback, IntPtr.Zero);
            }

            return results;
        }

        /// <summary>
        /// Restores and forcefully brings the target window to foreground, handling minimized windows automatically.
        /// </summary>
        public static bool FocusTarget(out TargetWindowInfo? focusedWindow, string hintText = "")
        {
            focusedWindow = null;
            var windows = FindTargetWindows();
            if (windows.Count == 0) return false;

            TargetWindowInfo target = windows[0];
            if (!string.IsNullOrEmpty(hintText))
            {
                string lowerHint = hintText.ToLowerInvariant();
                foreach (var w in windows)
                {
                    string lowerTitle = w.Title.ToLowerInvariant();
                    if (lowerHint.Contains(lowerTitle) || lowerTitle.Contains(lowerHint))
                    {
                        target = w;
                        break;
                    }

                    var words = lowerTitle.Split(new[] { ' ', '-', '_', '.', '\\', '/', '(', ')' }, StringSplitOptions.RemoveEmptyEntries);
                    bool matched = false;
                    foreach (var word in words)
                    {
                        if (word.Length >= 4 && lowerHint.Contains(word))
                        {
                            target = w;
                            matched = true;
                            break;
                        }
                    }
                    if (matched) break;
                }
            }

            focusedWindow = target;
            return ForceForegroundWindow(target.Handle);
        }

        /// <summary>
        /// Robust Windows API routine to restore and bring any window to front across modern Windows versions.
        /// </summary>
        public static bool ForceForegroundWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero) return false;

            uint foreThread = 0;
            IntPtr foreHwnd = GetForegroundWindow();
            if (foreHwnd != IntPtr.Zero)
            {
                foreThread = GetWindowThreadProcessId(foreHwnd, out _);
            }
            uint currentThread = GetCurrentThreadId();

            // Simulate ALT key tap to grant SetForegroundWindow permission
            keybd_event(VK_MENU, 0, 0, UIntPtr.Zero);
            keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);

            bool attached = false;
            if (foreThread != 0 && foreThread != currentThread)
            {
                attached = AttachThreadInput(currentThread, foreThread, true);
            }

            // Always un-minimize and maximize window to full screen
            OpenIcon(hWnd);
            ShowWindowAsync(hWnd, SW_MAXIMIZE);
            ShowWindow(hWnd, SW_MAXIMIZE);

            // Bring to top using TOPMOST / NOTOPMOST trick (forces Windows DWM reordering)
            SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);

            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);
            SwitchToThisWindow(hWnd, true);

            if (attached)
            {
                AttachThreadInput(currentThread, foreThread, false);
            }

            return true;
        }

        /// <summary>
        /// Minimizes active VS Code windows when a prompt is sent.
        /// </summary>
        public static bool MinimizeTarget()
        {
            var windows = FindTargetWindows();
            if (windows.Count == 0) return false;

            foreach (var w in windows)
            {
                if (!w.IsMinimized)
                {
                    ShowWindowAsync(w.Handle, SW_MINIMIZE);
                }
            }
            return true;
        }
    }
}
