using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VSCodeFocusNotifier
{
    public class MainForm : Form
    {
        // The same "agent finished" event can arrive from a transcript and from a Windows notification.
        private static readonly TimeSpan FocusDedupWindow = TimeSpan.FromSeconds(3);
        private const int MinimizeDelayMs = 300;

        private readonly AppSettings _settings;
        private readonly NotificationListenerService _notificationListener;
        private readonly AgentActivityListenerService _agentListener;

        // Tray
        private NotifyIcon _trayIcon = null!;
        private ContextMenuStrip _trayMenu = null!;
        private ToolStripMenuItem _trayMenuAutoFocus = null!;
        private ToolStripMenuItem _trayMenuAutoMinimize = null!;

        // Window controls
        private CheckBox _chkAutoFocus = null!;
        private CheckBox _chkAutoMinimizeOnPrompt = null!;
        private CheckBox _chkStartWithWindows = null!;

        private int _totalTriggers = 0;
        private bool _hasShownMinimizeTip = false;
        private bool _allowExit = false;
        private bool _servicesStarted = false;
        private bool _servicesStopped = false;
        private DateTime _lastFocusUtc = DateTime.MinValue;

        public MainForm(AppSettings settings)
        {
            _settings = settings;
            _notificationListener = new NotificationListenerService();
            _agentListener = new AgentActivityListenerService();

            InitializeUI();
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            // Start listening only once the window handle exists, so every event can be marshalled to the UI thread.
            if (!_servicesStarted)
            {
                _servicesStarted = true;
                SetupServices();
            }
        }

        private void InitializeUI()
        {
            Text = "Prompt And Dip";
            Size = new Size(490, 155);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(30, 30, 30);
            ForeColor = Color.FromArgb(230, 230, 230);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            Icon = IconHelper.CreateAppIcon();

            // Setup Tray Menu (Right-click)
            _trayMenu = new ContextMenuStrip();
            _trayMenu.BackColor = Color.FromArgb(37, 37, 38);
            _trayMenu.ForeColor = Color.White;

            var itemOpen = new ToolStripMenuItem("Settings", null, (s, e) => ShowDashboard());
            itemOpen.Font = new Font(itemOpen.Font, FontStyle.Bold);

            _trayMenuAutoFocus = new ToolStripMenuItem("Auto-Focus Enabled", null, (s, e) =>
            {
                _settings.AutoFocusEnabled = !_settings.AutoFocusEnabled;
                _settings.Save();
                _chkAutoFocus.Checked = _settings.AutoFocusEnabled;
                UpdateUIStatus();
            })
            {
                Checked = _settings.AutoFocusEnabled
            };

            _trayMenuAutoMinimize = new ToolStripMenuItem("Auto-Minimize Enabled", null, (s, e) =>
            {
                _settings.AutoMinimizeOnPrompt = !_settings.AutoMinimizeOnPrompt;
                _settings.Save();
                _chkAutoMinimizeOnPrompt.Checked = _settings.AutoMinimizeOnPrompt;
                UpdateUIStatus();
            })
            {
                Checked = _settings.AutoMinimizeOnPrompt
            };

            var itemExit = new ToolStripMenuItem("Exit", null, (s, e) =>
            {
                QuitApplication();
            });

            _trayMenu.Items.Add(itemOpen);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayMenuAutoFocus);
            _trayMenu.Items.Add(_trayMenuAutoMinimize);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(itemExit);

            _trayIcon = new NotifyIcon
            {
                Icon = IconHelper.CreateTrayIcon(),
                Text = "Prompt And Dip",
                Visible = true,
                ContextMenuStrip = _trayMenu
            };

            // Open window on either single-click or double-click on tray icon
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ShowDashboard();
                }
            };
            _trayIcon.DoubleClick += (s, e) => ShowDashboard();

            // Content Panel
            var pnlBody = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(25, 18, 25, 15),
                AutoScroll = false
            };

            int y = 14;

            _chkAutoFocus = new CheckBox
            {
                Text = "Enable Auto-Focus (restore & maximize VS Code when agent finishes)",
                Checked = _settings.AutoFocusEnabled,
                AutoSize = true,
                Location = new Point(20, y),
                ForeColor = Color.White
            };
            _chkAutoFocus.CheckedChanged += (s, e) =>
            {
                _settings.AutoFocusEnabled = _chkAutoFocus.Checked;
                _settings.Save();
                UpdateUIStatus();
            };
            pnlBody.Controls.Add(_chkAutoFocus);
            y += 32;

            _chkAutoMinimizeOnPrompt = new CheckBox
            {
                Text = "Auto-minimize VS Code when sending a prompt",
                Checked = _settings.AutoMinimizeOnPrompt,
                AutoSize = true,
                Location = new Point(20, y),
                ForeColor = Color.White
            };
            _chkAutoMinimizeOnPrompt.CheckedChanged += (s, e) =>
            {
                _settings.AutoMinimizeOnPrompt = _chkAutoMinimizeOnPrompt.Checked;
                _settings.Save();
                UpdateUIStatus();
            };
            pnlBody.Controls.Add(_chkAutoMinimizeOnPrompt);
            y += 32;

            _chkStartWithWindows = new CheckBox
            {
                Text = "Launch on Windows startup (runs in background)",
                Checked = _settings.StartWithWindows,
                AutoSize = true,
                Location = new Point(20, y),
                ForeColor = Color.White
            };
            _chkStartWithWindows.CheckedChanged += (s, e) =>
            {
                _settings.StartWithWindows = _chkStartWithWindows.Checked;
                _settings.Save();
                UpdateUIStatus();
            };
            pnlBody.Controls.Add(_chkStartWithWindows);

            Controls.Add(pnlBody);
        }

        private void SetupServices()
        {
            _notificationListener.NotificationTriggered += (source, payload) => RunOnUiThread(() => ExecuteFocus(source, payload));
            _agentListener.PromptSent += workspace => RunOnUiThread(OnPromptSent);
            _agentListener.AgentFinished += workspace => RunOnUiThread(() => ExecuteFocus("Agent", workspace));

            _notificationListener.Start();
            _agentListener.Start();

            UpdateUIStatus();
        }

        /// <summary>Services raise events on background threads; all UI and window work happens on the UI thread.</summary>
        private void RunOnUiThread(Action action)
        {
            try
            {
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(action);
                }
            }
            catch (InvalidOperationException) { } // Includes ObjectDisposedException: the form is closing.
        }

        private async void OnPromptSent()
        {
            try
            {
                if (!_settings.AutoMinimizeOnPrompt) return;

                // Give the editor a moment to finish handling the submit before minimizing it.
                await Task.Delay(MinimizeDelayMs);
                if (_settings.AutoMinimizeOnPrompt)
                {
                    WindowFocusManager.MinimizeTarget();
                }
            }
            catch { }
        }

        public void ExecuteFocus(string source, string hint)
        {
            if (!_settings.AutoFocusEnabled && !source.Equals("Manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (now - _lastFocusUtc < FocusDedupWindow)
            {
                return;
            }

            bool success = WindowFocusManager.FocusTarget(out var target, hint);
            if (success && target != null)
            {
                _lastFocusUtc = now;
                _totalTriggers++;
                _trayIcon.Text = $"Prompt And Dip ({_totalTriggers} triggers)";
            }
        }

        private void UpdateUIStatus()
        {
            _trayMenuAutoFocus.Checked = _settings.AutoFocusEnabled;
            _trayMenuAutoMinimize.Checked = _settings.AutoMinimizeOnPrompt;
        }

        public void ShowDashboard()
        {
            Show();
            WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
        }

        public void QuitApplication()
        {
            _allowExit = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window by the user minimizes to the System Tray unless explicitly exiting.
            // Windows shutdown/logoff and other close reasons must never be cancelled.
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();

                if (!_hasShownMinimizeTip)
                {
                    _trayIcon.ShowBalloonTip(2500, "Prompt And Dip", "App is running in background. Click tray icon to open.", ToolTipIcon.Info);
                    _hasShownMinimizeTip = true;
                }
                return;
            }

            StopServices();
            base.OnFormClosing(e);
        }

        private void StopServices()
        {
            if (_servicesStopped) return;
            _servicesStopped = true;

            _notificationListener.Dispose();
            _agentListener.Dispose();
            _trayIcon.Visible = false;
            var trayIconImage = _trayIcon.Icon;
            _trayIcon.Icon = null;
            trayIconImage?.Dispose();
            _trayIcon.Dispose();
        }
    }
}
