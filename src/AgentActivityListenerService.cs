using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Timer = System.Threading.Timer;

namespace VSCodeFocusNotifier
{
    /// <summary>
    /// Watches the local transcripts written by coding agents (Claude Code, Antigravity, and Codex)
    /// and reports when the user sends a prompt and when the agent has really finished working.
    ///
    /// Claude Code and Antigravity can end a turn while work they started is still running in the
    /// background (a background command or subagent): they stop and are woken again when that work
    /// completes. Such a pause is not the end of the task, so a finished turn only counts while no
    /// background work is pending (except when the agent explicitly asks the user a question). If
    /// background work never reports back (a dev server, for example), the turn counts as finished
    /// once the transcript has been quiet for <see cref="QuietTimeout"/>.
    /// </summary>
    public sealed class AgentActivityListenerService : IDisposable
    {
        /// <summary>Raised when the user submits a prompt. Argument: workspace folder name, or "" if unknown.</summary>
        public event Action<string>? PromptSent;

        /// <summary>Raised when the agent finishes its task. Argument: workspace folder name, or "" if unknown.</summary>
        public event Action<string>? AgentFinished;

        /// <summary>
        /// How long a turn that ended with background work still pending must stay quiet before it
        /// counts as finished.
        /// </summary>
        private static readonly TimeSpan QuietTimeout = TimeSpan.FromMinutes(3);

        private const int ReadChunkBytes = 1024 * 1024;
        private const string SwarmPendingKey = "__swarm__";

        private static readonly Regex ClaudeTaskId =
            new(@"<task-id>([^<]+)</task-id>", RegexOptions.Compiled);

        private static readonly Regex AntigravityBackgroundTaskStart =
            new(@"Tool is running as a background task with task id:\s*(\S+)", RegexOptions.Compiled);

        private static readonly Regex AntigravitySubagentCreated =
            new(@"""conversationId""\s*:\s*""([^""]+)""", RegexOptions.Compiled);

        private static readonly Regex AntigravitySwarmStatusAdded =
            new(@"""status""\s*:\s*""added""", RegexOptions.Compiled);

        private static readonly Regex AntigravitySwarmWorkerName =
            new(@"""name""\s*:\s*""([^""]+)""", RegexOptions.Compiled);

        private static readonly Regex AntigravitySystemSender =
            new(@"\bsender=(\S+)", RegexOptions.Compiled);

        private static readonly Regex AntigravityTaskFinished =
            new(@"Task id ""([^""]+)"" finished with result:", RegexOptions.Compiled);

        private enum Agent { ClaudeCode, Antigravity, Codex }
        private enum Activity { None, PromptSent, Finished, FinishedImmediate }

        /// <summary>What is known about one transcript file. Guarded by <see cref="_lock"/>.</summary>
        private sealed class Transcript
        {
            public Transcript(string path, Agent agent, long historyEnd)
            {
                Path = path;
                Agent = agent;
                HistoryEnd = historyEnd;
            }

            public string Path { get; }
            public Agent Agent { get; }

            /// <summary>Bytes before this offset were written before the service started: they update the state but never raise events.</summary>
            public long HistoryEnd { get; }

            /// <summary>Offset of the first byte not read yet.</summary>
            public long Offset { get; set; }

            /// <summary>Background commands and subagents that the agent started and that have not reported back.</summary>
            public HashSet<string> PendingWork { get; } = new(StringComparer.Ordinal);

            /// <summary>True once a USER_INPUT step has been seen (distinguishes main Antigravity conversations from subagents).</summary>
            public bool HasUserInput { get; set; }

            /// <summary>True when session metadata marks this transcript as a subagent (e.g. Codex subagent threads).</summary>
            public bool IsSubagent { get; set; }

            public string Workspace { get; set; } = "";

            /// <summary>Set while a finish is waiting for the transcript to go quiet; increments cancel it.</summary>
            public int DeferredGeneration { get; set; }
            public Timer? DeferredTimer { get; set; }
        }

        private readonly List<FileSystemWatcher> _watchers = new();
        private readonly Dictionary<string, Transcript> _transcripts = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _lock = new();
        private volatile bool _isDisposed;

        public void Start()
        {
            if (_isDisposed) return;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddWatcher(Path.Combine(home, ".claude", "projects"), "*.jsonl", Agent.ClaudeCode);
            AddWatcher(Path.Combine(home, ".gemini", "antigravity", "brain"), "transcript.jsonl", Agent.Antigravity);

            string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME") ?? "";
            if (string.IsNullOrWhiteSpace(codexHome)) codexHome = Path.Combine(home, ".codex");
            AddWatcher(Path.Combine(codexHome, "sessions"), "*.jsonl", Agent.Codex);
        }

        private void AddWatcher(string directory, string filter, Agent agent)
        {
            if (!Directory.Exists(directory)) return;

            try
            {
                lock (_lock)
                {
                    // Remember where every existing transcript ends, so that its history is only used to
                    // rebuild state (which background work is still pending) and is never replayed as events.
                    foreach (var file in Directory.EnumerateFiles(directory, filter, SearchOption.AllDirectories))
                    {
                        try { _transcripts[file] = new Transcript(file, agent, new FileInfo(file).Length); } catch { }
                    }
                }

                var watcher = new FileSystemWatcher(directory)
                {
                    Filter = filter,
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    InternalBufferSize = 64 * 1024
                };
                FileSystemEventHandler handler = (s, e) => OnFileChanged(e.FullPath, agent);
                watcher.Changed += handler;
                watcher.Created += handler;
                watcher.EnableRaisingEvents = true;
                _watchers.Add(watcher);
            }
            catch { }
        }

        private void OnFileChanged(string path, Agent agent)
        {
            if (_isDisposed) return;

            // Claude Code subagents write their own transcripts under "<session>\subagents\"; their
            // turns are not the user's conversation.
            if (agent == Agent.ClaudeCode &&
                path.Contains($"{Path.DirectorySeparatorChar}subagents{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var detected = new List<(Activity Activity, string Workspace)>();

            lock (_lock)
            {
                if (_isDisposed) return;

                if (!_transcripts.TryGetValue(path, out var transcript))
                {
                    // A transcript first seen after start-up is new: all of it is live.
                    transcript = new Transcript(path, agent, 0);
                    _transcripts[path] = transcript;
                }

                ReadNewLines(transcript, (line, isLive) =>
                {
                    Activity activity;
                    bool isStep;
                    if (agent == Agent.ClaudeCode)
                        activity = ProcessClaudeCodeLine(transcript, line, out isStep);
                    else if (agent == Agent.Antigravity)
                        activity = ProcessAntigravityLine(transcript, line, out isStep);
                    else
                        activity = ProcessCodexLine(transcript, line, out isStep);

                    if (!isLive) return;

                    // Any new step means the agent (or the user) is active again: a pending finish is stale.
                    if (isStep) CancelDeferredFinish(transcript);

                    if (activity == Activity.PromptSent)
                    {
                        detected.Add((activity, transcript.Workspace));
                    }
                    else if (activity == Activity.FinishedImmediate)
                    {
                        detected.Add((Activity.Finished, transcript.Workspace));
                    }
                    else if (activity == Activity.Finished)
                    {
                        if (transcript.PendingWork.Count == 0) detected.Add((activity, transcript.Workspace));
                        else ScheduleDeferredFinish(transcript);
                    }
                });
            }

            // Raise outside the lock so subscribers can never block the reader.
            foreach (var (activity, workspace) in detected)
            {
                if (_isDisposed) return;
                if (activity == Activity.PromptSent) PromptSent?.Invoke(workspace);
                else AgentFinished?.Invoke(workspace);
            }
        }

        private void ScheduleDeferredFinish(Transcript transcript)
        {
            int generation = ++transcript.DeferredGeneration;
            transcript.DeferredTimer?.Dispose();
            transcript.DeferredTimer = new Timer(_ => OnDeferredFinishElapsed(transcript, generation), null, QuietTimeout, Timeout.InfiniteTimeSpan);
        }

        private static void CancelDeferredFinish(Transcript transcript)
        {
            if (transcript.DeferredTimer == null) return;
            transcript.DeferredGeneration++;
            transcript.DeferredTimer.Dispose();
            transcript.DeferredTimer = null;
        }

        private void OnDeferredFinishElapsed(Transcript transcript, int generation)
        {
            string workspace;
            lock (_lock)
            {
                if (_isDisposed || transcript.DeferredGeneration != generation) return;
                CancelDeferredFinish(transcript);
                workspace = transcript.Workspace;
            }

            AgentFinished?.Invoke(workspace);
        }

        /// <summary>
        /// Passes each complete line appended since the last read to <paramref name="onLine"/>, with whether
        /// it was written after the service started. A trailing partial line is left for the next read, so a
        /// line is never parsed while the writer is still writing it.
        /// </summary>
        private static void ReadNewLines(Transcript transcript, Action<string, bool> onLine)
        {
            try
            {
                using var fs = new FileStream(transcript.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

                if (fs.Length < transcript.Offset)
                {
                    // The file was truncated or rewritten: start over.
                    transcript.Offset = 0;
                    transcript.PendingWork.Clear();
                    transcript.HasUserInput = false;
                    transcript.IsSubagent = false;
                }
                if (fs.Length == transcript.Offset) return;

                fs.Seek(transcript.Offset, SeekOrigin.Begin);
                var pending = new List<byte>();
                long chunkStart = transcript.Offset;
                var buffer = new byte[ReadChunkBytes];
                int read;

                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    long chunkOffset = chunkStart;
                    chunkStart += read;
                    int start = 0;
                    for (int i = 0; i < read; i++)
                    {
                        if (buffer[i] != (byte)'\n') continue;

                        string line;
                        if (pending.Count > 0)
                        {
                            for (int j = start; j < i; j++) pending.Add(buffer[j]);
                            line = Encoding.UTF8.GetString(pending.ToArray());
                            pending.Clear();
                        }
                        else
                        {
                            line = Encoding.UTF8.GetString(buffer, start, i - start);
                        }

                        long lineEnd = chunkOffset + i + 1;
                        transcript.Offset = lineEnd;
                        start = i + 1;

                        line = line.TrimEnd('\r');
                        if (!string.IsNullOrWhiteSpace(line))
                        {
                            onLine(line, lineEnd > transcript.HistoryEnd);
                        }
                    }

                    for (int j = start; j < read; j++) pending.Add(buffer[j]);
                }
            }
            catch { }
        }

        /// <summary>
        /// Claude Code: a prompt is a "user" entry typed by the person (not a tool result, meta entry,
        /// background-task notification, interruption or local slash command); the turn ends with an
        /// "assistant" entry whose stop_reason is "end_turn", or with an API error message.
        /// Background commands and agents are pending from their launch until their task notification, or
        /// until the person's next prompt: a session that was closed or resumed loses its background work
        /// without any notification, and a stale entry would otherwise delay every later finish.
        /// </summary>
        private static Activity ProcessClaudeCodeLine(Transcript transcript, string line, out bool isStep)
        {
            isStep = false;

            // A background command or agent reported back. Depending on whether the agent was busy, the
            // notification is recorded as a user entry, a queued attachment or a queue operation.
            if (line.Contains("<task-notification>", StringComparison.Ordinal))
            {
                foreach (Match m in ClaudeTaskId.Matches(line)) transcript.PendingWork.Remove(m.Groups[1].Value.Trim());
            }

            if (!line.Contains("\"type\":\"user\"") && !line.Contains("\"type\":\"assistant\"")) return Activity.None;

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Activity.None;
                if (GetBool(root, "isSidechain")) return Activity.None;

                string type = GetString(root, "type");
                if (type != "user" && type != "assistant") return Activity.None;
                if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
                {
                    return Activity.None;
                }

                isStep = true;
                string workspace = FolderName(GetString(root, "cwd"));
                if (workspace.Length > 0) transcript.Workspace = workspace;

                if (type == "assistant")
                {
                    bool endTurn = GetString(message, "stop_reason") == "end_turn";
                    return endTurn || GetBool(root, "isApiErrorMessage") ? Activity.Finished : Activity.None;
                }

                // A tool result that launched background work: a command (run_in_background, or moved to
                // the background after timing out) or an asynchronous agent.
                if (root.TryGetProperty("toolUseResult", out var toolResult) && toolResult.ValueKind == JsonValueKind.Object)
                {
                    string backgroundTaskId = GetString(toolResult, "backgroundTaskId");
                    if (backgroundTaskId.Length > 0) transcript.PendingWork.Add(backgroundTaskId);

                    string agentId = GetString(toolResult, "agentId");
                    if (agentId.Length > 0 && GetBool(toolResult, "isAsync")) transcript.PendingWork.Add(agentId);
                }

                if (GetBool(root, "isMeta") || GetBool(root, "isCompactSummary")) return Activity.None;
                if (!message.TryGetProperty("content", out var content)) return Activity.None;

                string text = "";
                if (content.ValueKind == JsonValueKind.String)
                {
                    text = content.GetString() ?? "";
                }
                else if (content.ValueKind == JsonValueKind.Array)
                {
                    bool hasTypedContent = false;
                    foreach (var item in content.EnumerateArray())
                    {
                        string itemType = item.ValueKind == JsonValueKind.Object ? GetString(item, "type") : "";
                        if (itemType == "tool_result") return Activity.None;
                        if (itemType == "text" && text.Length == 0) text = GetString(item, "text");
                        if (itemType == "text" || itemType == "image") hasTypedContent = true;
                    }
                    if (!hasTypedContent) return Activity.None;
                }

                // Background work reporting back (handled above). The agent resumes on it, but the person did not prompt.
                if (text.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal)) return Activity.None;

                // Newer versions record who wrote the entry; only a person's own prompt counts.
                if (root.TryGetProperty("origin", out var origin) && origin.ValueKind == JsonValueKind.Object &&
                    GetString(origin, "kind") is string kind && kind.Length > 0 && kind != "human")
                {
                    return Activity.None;
                }

                bool isPrompt;
                if (content.ValueKind == JsonValueKind.Array)
                {
                    // Every text block must be typed content, not an interruption or slash-command echo.
                    isPrompt = true;
                    foreach (var item in content.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && GetString(item, "type") == "text" &&
                            !IsTypedPrompt(GetString(item, "text")))
                        {
                            isPrompt = false;
                        }
                    }
                }
                else
                {
                    isPrompt = IsTypedPrompt(text);
                }

                if (!isPrompt) return Activity.None;
                transcript.PendingWork.Clear();
                return Activity.PromptSent;
            }
            catch { }

            return Activity.None;
        }

        private static bool IsTypedPrompt(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.TrimStart();

            // Interruptions are written as user entries, and local slash commands (/clear, /config, ...)
            // never produce an assistant turn, so neither should minimize VS Code.
            return !t.StartsWith("[Request interrupted", StringComparison.Ordinal) &&
                   !t.StartsWith("<command-", StringComparison.Ordinal) &&
                   !t.StartsWith("<local-command-", StringComparison.Ordinal) &&
                   !t.StartsWith("<task-notification>", StringComparison.Ordinal);
        }

        /// <summary>
        /// Antigravity: main user conversations always contain "USER_INPUT" steps, whereas subagent
        /// transcripts do not; transcripts that have never seen a "USER_INPUT" are ignored.
        /// Background tasks are tracked from "GENERIC" (RUNNING) steps until their "SYSTEM_MESSAGE"
        /// completion notice (or a server-restart reset, or the user's next prompt). A turn ends on a
        /// "PLANNER_RESPONSE" (DONE) step with no tool calls, or immediately when it calls "ask_question".
        /// </summary>
        private static Activity ProcessAntigravityLine(Transcript transcript, string line, out bool isStep)
        {
            isStep = false;
            if (!line.Contains("\"USER_INPUT\"", StringComparison.Ordinal) &&
                !line.Contains("\"GENERIC\"", StringComparison.Ordinal) &&
                !line.Contains("\"SYSTEM_MESSAGE\"", StringComparison.Ordinal) &&
                !line.Contains("\"PLANNER_RESPONSE\"", StringComparison.Ordinal))
            {
                return Activity.None;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Activity.None;

                string type = GetString(root, "type");
                switch (type)
                {
                    case "USER_INPUT":
                        transcript.HasUserInput = true;
                        transcript.PendingWork.Clear();
                        isStep = true;
                        return Activity.PromptSent;

                    case "GENERIC":
                    {
                        string status = GetString(root, "status");
                        string content = GetString(root, "content");
                        if (status == "RUNNING")
                        {
                            if (content.Contains("Tool is running as a background task with task id:", StringComparison.Ordinal))
                            {
                                foreach (Match m in AntigravityBackgroundTaskStart.Matches(content))
                                {
                                    string id = m.Groups[1].Value.Trim();
                                    if (id.Length > 0) transcript.PendingWork.Add(id);
                                }
                                isStep = true;
                            }
                        }
                        else if (status == "DONE")
                        {
                            if (content.Contains("Created the following subagent:", StringComparison.Ordinal))
                            {
                                foreach (Match m in AntigravitySubagentCreated.Matches(content))
                                {
                                    string id = m.Groups[1].Value.Trim();
                                    if (id.Length > 0)
                                    {
                                        transcript.PendingWork.Add(id);
                                        isStep = true;
                                    }
                                }
                            }
                            if (AntigravitySwarmStatusAdded.IsMatch(content))
                            {
                                var nameMatch = AntigravitySwarmWorkerName.Match(content);
                                if (nameMatch.Success)
                                {
                                    string workerName = nameMatch.Groups[1].Value.Trim();
                                    if (workerName.Length > 0 && !IsSwarmUtilityWorker(workerName))
                                    {
                                        transcript.PendingWork.Add(SwarmPendingKey);
                                        isStep = true;
                                    }
                                }
                            }
                        }
                        return Activity.None;
                    }

                    case "SYSTEM_MESSAGE":
                    {
                        string content = GetString(root, "content");
                        if (content.Contains("All your subagents and background tasks have been stopped", StringComparison.Ordinal))
                        {
                            transcript.PendingWork.Clear();
                            isStep = true;
                        }
                        if (content.Contains("[swarm] new board message", StringComparison.Ordinal))
                        {
                            transcript.PendingWork.Remove(SwarmPendingKey);
                            isStep = true;
                        }
                        foreach (Match m in AntigravitySystemSender.Matches(content))
                        {
                            string id = m.Groups[1].Value.Trim();
                            if (id.Length > 0)
                            {
                                transcript.PendingWork.Remove(id);
                                isStep = true;
                            }
                        }
                        foreach (Match m in AntigravityTaskFinished.Matches(content))
                        {
                            string id = m.Groups[1].Value.Trim();
                            if (id.Length > 0)
                            {
                                transcript.PendingWork.Remove(id);
                                isStep = true;
                            }
                        }
                        return Activity.None;
                    }

                    case "PLANNER_RESPONSE":
                        if (!transcript.HasUserInput || GetString(root, "status") != "DONE")
                        {
                            return Activity.None;
                        }

                        isStep = true;

                        if (!root.TryGetProperty("tool_calls", out var toolCalls) || toolCalls.ValueKind == JsonValueKind.Null)
                        {
                            return Activity.Finished;
                        }

                        if (toolCalls.ValueKind == JsonValueKind.Array)
                        {
                            int count = 0;
                            bool askQuestion = false;
                            foreach (var call in toolCalls.EnumerateArray())
                            {
                                count++;
                                if (call.ValueKind != JsonValueKind.Object) continue;

                                string callName = GetString(call, "name");
                                if (callName == "ask_question")
                                {
                                    askQuestion = true;
                                }
                                else if (callName == "send_message" &&
                                         call.TryGetProperty("args", out var sendArgs) &&
                                         sendArgs.ValueKind == JsonValueKind.Object)
                                {
                                    string recipient = UnquoteArg(GetString(sendArgs, "Recipient")).Trim();
                                    if (recipient.Length > 0) transcript.PendingWork.Add(recipient);
                                }
                                else if (callName == "post_message" &&
                                         call.TryGetProperty("args", out var postArgs) &&
                                         postArgs.ValueKind == JsonValueKind.Object)
                                {
                                    string text = UnquoteArg(GetString(postArgs, "text"));
                                    if (text.Contains('@'))
                                    {
                                        transcript.PendingWork.Add(SwarmPendingKey);
                                    }
                                    else if (text.TrimStart().StartsWith("[done]", StringComparison.OrdinalIgnoreCase))
                                    {
                                        transcript.PendingWork.Remove(SwarmPendingKey);
                                    }
                                }
                            }
                            if (askQuestion) return Activity.FinishedImmediate;
                            if (count == 0) return Activity.Finished;
                        }

                        return Activity.None;
                }
            }
            catch { }

            return Activity.None;
        }

        /// <summary>
        /// Codex: reads session metadata for workspace and subagent detection, turn context for workspace
        /// updates, and event messages (or top-level events) for "user_message" and "task_complete".
        /// Subagent sessions are ignored.
        /// </summary>
        private static Activity ProcessCodexLine(Transcript transcript, string line, out bool isStep)
        {
            isStep = false;
            if (!line.Contains("\"session_meta\"", StringComparison.Ordinal) &&
                !line.Contains("\"turn_context\"", StringComparison.Ordinal) &&
                !line.Contains("\"event_msg\"", StringComparison.Ordinal) &&
                !line.Contains("\"user_message\"", StringComparison.Ordinal) &&
                !line.Contains("\"task_complete\"", StringComparison.Ordinal))
            {
                return Activity.None;
            }

            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return Activity.None;

                string type = GetString(root, "type");
                if (type == "session_meta")
                {
                    if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                    {
                        string workspace = FolderName(GetString(payload, "cwd"));
                        if (workspace.Length > 0) transcript.Workspace = workspace;

                        if (GetString(payload, "parent_thread_id").Length > 0)
                        {
                            transcript.IsSubagent = true;
                        }
                        else if (payload.TryGetProperty("source", out var source))
                        {
                            if (source.ValueKind == JsonValueKind.String &&
                                string.Equals(source.GetString(), "subagent", StringComparison.OrdinalIgnoreCase))
                            {
                                transcript.IsSubagent = true;
                            }
                            else if (source.ValueKind == JsonValueKind.Object &&
                                     source.TryGetProperty("subagent", out _))
                            {
                                transcript.IsSubagent = true;
                            }
                        }
                    }
                    return Activity.None;
                }

                if (transcript.IsSubagent) return Activity.None;

                switch (type)
                {
                    case "turn_context":
                        if (root.TryGetProperty("payload", out var turnPayload) && turnPayload.ValueKind == JsonValueKind.Object)
                        {
                            string workspace = FolderName(GetString(turnPayload, "cwd"));
                            if (workspace.Length > 0) transcript.Workspace = workspace;
                            isStep = true;
                        }
                        return Activity.None;

                    case "event_msg":
                        if (root.TryGetProperty("payload", out var eventPayload) && eventPayload.ValueKind == JsonValueKind.Object)
                        {
                            string eventType = GetString(eventPayload, "type");
                            isStep = true;
                            if (eventType == "user_message")
                            {
                                transcript.PendingWork.Clear();
                                return Activity.PromptSent;
                            }
                            if (eventType == "task_complete")
                            {
                                return Activity.Finished;
                            }
                        }
                        return Activity.None;

                    case "user_message":
                        isStep = true;
                        transcript.PendingWork.Clear();
                        return Activity.PromptSent;

                    case "task_complete":
                        isStep = true;
                        return Activity.Finished;
                }
            }
            catch { }

            return Activity.None;
        }

        private static bool IsSwarmUtilityWorker(string name) =>
            name.Equals("monitor", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("monitor-", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("narrator", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("narrator-", StringComparison.OrdinalIgnoreCase);

        private static string UnquoteArg(string value)
        {
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                try
                {
                    return JsonSerializer.Deserialize<string>(value) ?? value.Substring(1, value.Length - 2);
                }
                catch
                {
                    return value.Substring(1, value.Length - 2);
                }
            }
            return value;
        }

        private static string GetString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";

        private static bool GetBool(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        private static string FolderName(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            try { return Path.GetFileName(path.TrimEnd('\\', '/')); } catch { return ""; }
        }

        public void Dispose()
        {
            _isDisposed = true;
            foreach (var watcher in _watchers)
            {
                try { watcher.Dispose(); } catch { }
            }
            _watchers.Clear();

            lock (_lock)
            {
                foreach (var transcript in _transcripts.Values) CancelDeferredFinish(transcript);
            }
        }
    }
}
