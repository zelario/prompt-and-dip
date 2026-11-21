using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VSCodeFocusNotifier
{
    public class PromptSentListenerService : IDisposable
    {
        public event Action? PromptSent;

        private readonly AppSettings _settings;
        private FileSystemWatcher? _antigravityWatcher;
        private FileSystemWatcher? _claudeWatcher;
        private DateTime _lastTriggerTime = DateTime.MinValue;
        private readonly object _lock = new();
        private bool _isDisposed;

        public PromptSentListenerService(AppSettings settings)
        {
            _settings = settings;
        }

        public void Start()
        {
            if (_isDisposed) return;

            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            // Antigravity brain watcher
            string antigravityBrain = Path.Combine(userProfile, @".gemini\antigravity\brain");
            if (Directory.Exists(antigravityBrain))
            {
                try
                {
                    _antigravityWatcher = new FileSystemWatcher(antigravityBrain)
                    {
                        Filter = "transcript.jsonl",
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true
                    };
                    _antigravityWatcher.Changed += (s, e) => OnFileModified(e.FullPath, "USER_INPUT");
                }
                catch { }
            }

            // Claude Code projects watcher
            string claudeProjects = Path.Combine(userProfile, @".claude\projects");
            if (Directory.Exists(claudeProjects))
            {
                try
                {
                    _claudeWatcher = new FileSystemWatcher(claudeProjects)
                    {
                        Filter = "*.jsonl",
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true
                    };
                    _claudeWatcher.Changed += (s, e) => OnFileModified(e.FullPath, "last-prompt");
                }
                catch { }
            }
        }

        private void OnFileModified(string filePath, string marker)
        {
            if (_isDisposed || !_settings.AutoMinimizeOnPrompt) return;

            lock (_lock)
            {
                // Debounce triggers by 1.5 seconds
                if ((DateTime.Now - _lastTriggerTime).TotalSeconds < 1.5)
                {
                    return;
                }

                try
                {
                    // Allow file writer to finish write
                    Thread.Sleep(80);

                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length == 0) return;

                    // Read last 1KB to verify marker
                    long readLength = Math.Min(1024, fs.Length);
                    fs.Seek(-readLength, SeekOrigin.End);

                    byte[] buffer = new byte[readLength];
                    int bytesRead = fs.Read(buffer, 0, (int)readLength);
                    string tail = System.Text.Encoding.UTF8.GetString(buffer, 0, bytesRead);

                    if (tail.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        _lastTriggerTime = DateTime.Now;
                        Task.Run(() => PromptSent?.Invoke());
                    }
                }
                catch { }
            }
        }

        public void Dispose()
        {
            _isDisposed = true;
            _antigravityWatcher?.Dispose();
            _claudeWatcher?.Dispose();
        }
    }
}
