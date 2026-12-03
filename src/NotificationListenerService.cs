using System;
using System.IO;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;

namespace VSCodeFocusNotifier
{
    public class NotificationListenerService : IDisposable
    {
        public event Action<string, string>? NotificationTriggered;
        public event Action<string>? StatusChanged;

        private readonly string _dbPath;
        private FileSystemWatcher? _watcher;
        private System.Threading.Timer? _pollTimer;

        // -1 = baseline not read yet; the first successful check only records the baseline, so
        // notifications that already existed are never replayed as new ones.
        private long _lastMaxOrder = -1;
        private volatile bool _isDisposed;
        private readonly object _checkLock = new();

        public bool IsListening { get; private set; }

        public NotificationListenerService()
        {
            _dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Windows\Notifications\wpndatabase.db"
            );
        }

        public bool Start()
        {
            if (_isDisposed) return false;

            try
            {
                if (!File.Exists(_dbPath))
                {
                    StatusChanged?.Invoke("Base de notificações do Windows não encontrada.");
                    return false;
                }

                _lastMaxOrder = GetCurrentMaxOrder() ?? -1;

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
                return true;
            }
            catch (Exception ex)
            {
                StatusChanged?.Invoke($"Erro ao iniciar monitor: {ex.Message}");
                return false;
            }
        }

        /// <summary>Returns the highest notification order, 0 for an empty table, or null if the database could not be read.</summary>
        private long? GetCurrentMaxOrder()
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
                return 0;
            }
            catch
            {
                return null;
            }
        }

        private void CheckForNewNotifications()
        {
            if (_isDisposed) return;
            if (!Monitor.TryEnter(_checkLock)) return;

            try
            {
                if (_lastMaxOrder < 0)
                {
                    long? baseline = GetCurrentMaxOrder();
                    if (baseline.HasValue) _lastMaxOrder = baseline.Value;
                    return;
                }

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
            // Each toast is stored twice: the toast itself and an empty condensed copy. Only the toast counts.
            if (string.IsNullOrWhiteSpace(payload)) return false;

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
