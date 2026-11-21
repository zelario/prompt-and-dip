using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace VSCodeFocusNotifier
{
    public class NotificationListenerService : IDisposable
    {
        public event Action<string, string>? NotificationTriggered;
        public event Action<string>? StatusChanged;

        private readonly AppSettings _settings;
        private readonly string _dbPath;
        private FileSystemWatcher? _watcher;
        private System.Threading.Timer? _pollTimer;
        private long _lastMaxOrder = -1;
        private bool _isDisposed;
        private readonly object _checkLock = new();

        public bool IsListening { get; private set; }

        public NotificationListenerService(AppSettings settings)
        {
            _settings = settings;
            _dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Windows\Notifications\wpndatabase.db"
            );
        }

        public Task<bool> StartAsync()
        {
            if (_isDisposed) return Task.FromResult(false);

            try
            {
                if (!File.Exists(_dbPath))
                {
                    StatusChanged?.Invoke("Base de notificações do Windows não encontrada.");
                    return Task.FromResult(false);
                }

                _lastMaxOrder = GetCurrentMaxOrder();

                // Watch wpndatabase for real-time notification events
                string dbDir = Path.GetDirectoryName(_dbPath)!;
                _watcher = new FileSystemWatcher(dbDir)
                {
                    Filter = "wpndatabase.db*",
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    EnableRaisingEvents = true
                };

                _watcher.Changed += (s, e) => CheckForNewNotifications();
                _watcher.Created += (s, e) => CheckForNewNotifications();

                // Backup polling timer every 500ms
                _pollTimer = new System.Threading.Timer(_ => CheckForNewNotifications(), null, 500, 500);

                IsListening = true;
                StatusChanged?.Invoke("Monitor de notificações do Windows ativo");
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Erro ao iniciar monitor: {ex.Message}");
                return Task.FromResult(false);
            }
        }

        private long GetCurrentMaxOrder()
        {
            try
            {
                string connStr = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    DefaultTimeout = 1
                }.ToString();

                using var conn = new SqliteConnection(connStr);
                conn.Open();

                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT MAX([Order]) FROM Notification";
                var result = cmd.ExecuteScalar();
                if (result != null && result != DBNull.Value)
                {
                    return Convert.ToInt64(result);
                }
            }
            catch { }
            return 0;
        }

        private void CheckForNewNotifications()
        {
            if (_isDisposed) return;
            if (!Monitor.TryEnter(_checkLock)) return;

            try
            {
                string connStr = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    DefaultTimeout = 1
                }.ToString();

                using var conn = new SqliteConnection(connStr);
                conn.Open();

                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT n.[Order], n.Id, h.PrimaryId, n.Payload
                    FROM Notification n
                    LEFT JOIN NotificationHandler h ON n.HandlerId = h.RecordId
                    WHERE n.[Order] > @lastOrder
                    ORDER BY n.[Order] ASC";
                cmd.Parameters.AddWithValue("@lastOrder", _lastMaxOrder);

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    long order = reader.GetInt64(0);
                    int nid = reader.GetInt32(1);
                    string appId = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    string payload = "";

                    if (!reader.IsDBNull(3))
                    {
                        var val = reader.GetValue(3);
                        if (val is byte[] bytes)
                        {
                            payload = Encoding.UTF8.GetString(bytes);
                        }
                        else
                        {
                            payload = val.ToString() ?? "";
                        }
                    }

                    if (order > _lastMaxOrder)
                    {
                        _lastMaxOrder = order;
                    }

                    if (CheckIfMatches(appId, payload))
                    {
                        NotificationTriggered?.Invoke(appId, payload);
                    }
                }
            }
            catch { }
            finally
            {
                Monitor.Exit(_checkLock);
            }
        }

        private static bool CheckIfMatches(string appId, string payload)
        {
            string combined = $"{appId} {payload}".ToLowerInvariant();

            // Match ANY notification originating from Visual Studio Code
            return combined.Contains("visual studio") ||
                   combined.Contains("visualstudio") ||
                   combined.Contains("vscode") ||
                   combined.Contains("microsoft.visualstudiocode") ||
                   appId.Equals("Code", StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose()
        {
            _isDisposed = true;
            _watcher?.Dispose();
            _pollTimer?.Dispose();
        }
    }
}
