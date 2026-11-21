using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace VSCodeFocusNotifier
{
    public class MainForm : Form
    {
        private readonly AppSettings _settings;
        private readonly NotificationListenerService _notificationListener;
        private readonly PromptSentListenerService _promptListener;

        // Tray
        private NotifyIcon _trayIcon = null!;
        private ContextMenuStrip _trayMenu = null!;
        private ToolStripMenuItem _trayMenuToggle = null!;

        // Window controls
        private CheckBox _chkAutoFocus = null!;
        private CheckBox _chkAutoMinimizeOnPrompt = null!;
        private CheckBox _chkStartWithWindows = null!;

        private int _totalTriggers = 0;
        private bool _hasShownMinimizeTip = false;
        private bool _allowExit = false;

        public MainForm(AppSettings settings)
        {
            _settings = settings;
            _notificationListener = new NotificationListenerService(_settings);
            _promptListener = new PromptSentListenerService(_settings);

            InitializeUI();
            SetupServices();
        }

        private void InitializeUI()
        {
            Text = "Shameless Ahh";
            Size = new Size(490, 230);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(30, 30, 30);
            ForeColor = Color.FromArgb(230, 230, 230);
            Font = new Font("Segoe UI", 9.5f, FontStyle.Regular);

            var appIcon = IconHelper.CreateAppIcon();
            Icon = appIcon;

            // Setup Tray Menu
            _trayMenu = new ContextMenuStrip();
            _trayMenu.BackColor = Color.FromArgb(37, 37, 38);
            _trayMenu.ForeColor = Color.White;

            var itemOpen = new ToolStripMenuItem("Settings", null, (s, e) => ShowDashboard());
            itemOpen.Font = new Font(itemOpen.Font, FontStyle.Bold);

            _trayMenuToggle = new ToolStripMenuItem("Auto-Focus Enabled", null, (s, e) =>
            {
                _settings.AutoFocusEnabled = !_settings.AutoFocusEnabled;
                _settings.Save();
                _chkAutoFocus.Checked = _settings.AutoFocusEnabled;
                UpdateUIStatus();
            })
            {
                Checked = _settings.AutoFocusEnabled
            };

            var itemExit = new ToolStripMenuItem("Exit", null, (s, e) =>
            {
                QuitApplication();
            });

            _trayMenu.Items.Add(itemOpen);
            _trayMenu.Items.Add(_trayMenuToggle);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(itemExit);

            _trayIcon = new NotifyIcon
            {
                Icon = appIcon,
                Text = "Shameless Ahh",
                Visible = true,
                ContextMenuStrip = _trayMenu
            };

            // Open window on either single-click or double-click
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

            int y = 16;

            _chkAutoFocus = new CheckBox
            {
                Text = "Enable Auto-Focus (restore & maximize VS Code on notification)",
                Checked = _settings.AutoFocusEnabled,
                AutoSize = true,
                Location = new Point(20, y),
                ForeColor = Color.White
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
            pnlBody.Controls.Add(_chkStartWithWindows);
            y += 40;

            // Bottom Buttons Panel
            var pnlButtons = new Panel
            {
                Location = new Point(20, y),
                Size = new Size(430, 36)
            };

            // Save Button
            var btnSave = new Button
            {
                Text = "Save Settings",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(0, 122, 204),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(140, 34),
                Location = new Point(0, 0),
                Cursor = Cursors.Hand
            };
            btnSave.FlatAppearance.BorderSize = 0;
            btnSave.Click += (s, e) => SaveSettingsFromUI();

            // Exit Application Button
            var btnExit = new Button
            {
                Text = "Exit Application",
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                ForeColor = Color.White,
                BackColor = Color.FromArgb(180, 40, 40),
                FlatStyle = FlatStyle.Flat,
                Size = new Size(140, 34),
                Location = new Point(155, 0),
                Cursor = Cursors.Hand
            };
            btnExit.FlatAppearance.BorderSize = 0;
            btnExit.Click += (s, e) => QuitApplication();

            pnlButtons.Controls.Add(btnSave);
            pnlButtons.Controls.Add(btnExit);
            pnlBody.Controls.Add(pnlButtons);

            Controls.Add(pnlBody);
        }

        private async void SetupServices()
        {
            _notificationListener.NotificationTriggered += (source, reason) =>
            {
                try
                {
                    if (IsHandleCreated && !IsDisposed)
                    {
                        BeginInvoke(() => ExecuteFocus(source, reason));
                    }
                    else
                    {
                        ExecuteFocus(source, reason);
                    }
                }
                catch { }
            };

            _promptListener.PromptSent += () =>
            {
                try
                {
                    if (_settings.AutoMinimizeOnPrompt)
                    {
                        Task.Delay(300).ContinueWith(_ => WindowFocusManager.MinimizeTarget());
                    }
                }
                catch { }
            };

            await _notificationListener.StartAsync();
            _promptListener.Start();

            UpdateUIStatus();
        }

        public void ExecuteFocus(string source, string reason)
        {
            if (!_settings.AutoFocusEnabled && !source.Equals("Manual", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool success = WindowFocusManager.FocusTarget(out var target, reason);
            if (success && target != null)
            {
                _totalTriggers++;
                _trayIcon.Text = $"Shameless Ahh ({_totalTriggers} triggers)";
            }
        }

        private void SaveSettingsFromUI()
        {
            _settings.AutoFocusEnabled = _chkAutoFocus.Checked;
            _settings.AutoMinimizeOnPrompt = _chkAutoMinimizeOnPrompt.Checked;
            _settings.StartWithWindows = _chkStartWithWindows.Checked;

            _settings.Save();
            UpdateUIStatus();

            MessageBox.Show("Settings saved successfully.", "Shameless Ahh", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void UpdateUIStatus()
        {
            _trayMenuToggle.Checked = _settings.AutoFocusEnabled;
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
            _notificationListener?.Dispose();
            _promptListener?.Dispose();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            Environment.Exit(0);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing the window always minimizes to the System Tray unless explicitly exiting
            if (!_allowExit)
            {
                e.Cancel = true;
                Hide();

                if (!_hasShownMinimizeTip)
                {
                    _trayIcon.ShowBalloonTip(2500, "Shameless Ahh", "App is running in background. Click tray icon to open.", ToolTipIcon.Info);
                    _hasShownMinimizeTip = true;
                }
                return;
            }

            _notificationListener?.Dispose();
            _promptListener?.Dispose();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }

            Environment.Exit(0);
        }
    }
}
