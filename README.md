# Prompt And Dip

Automatically manages Visual Studio Code focus: minimizes VS Code when you send a prompt to a coding agent, and restores/maximizes it to full screen when the agent finishes.

## Features

- **Auto-Minimize on Prompt**: Minimizes VS Code when you send a prompt in Claude Code, Antigravity, or Codex.
- **Auto-Maximize when the agent finishes**: Restores and maximizes VS Code (the window of the agent's project, when it can be identified) as soon as the agent ends its turn.
- **Auto-Maximize on Notification**: Also restores VS Code when it shows a Windows notification, which covers agents that notify on completion.
- **Auto-Save**: Settings save immediately upon clicking any checkbox.
- **System Tray Controls**: Right-click the system tray icon to quickly toggle Auto-Focus, Auto-Minimize, or exit the application.

## How it detects agent activity

| Agent | Prompt sent | Agent finished |
|---|---|---|
| Claude Code | New user prompt in `~/.claude/projects/**/*.jsonl` | Assistant entry with `stop_reason: "end_turn"` in the same transcript |
| Antigravity | `USER_INPUT` step in `~/.gemini/antigravity/brain/**/transcript.jsonl` | `PLANNER_RESPONSE` (`DONE`) with no pending tool calls (or an `ask_question` call) in the same transcript |
| Codex | `user_message` in `~/.codex/sessions/**/*.jsonl` (or `$CODEX_HOME/sessions`) | `task_complete` in the same transcript |
| Other agents | — | Only if they show a Windows notification from VS Code |

Claude Code, Antigravity, and Codex need no Windows notifications. Codex resolves the workspace folder from `session_meta` / `turn_context` and ignores subagent sessions.

Claude Code and Antigravity can end a turn while a background command, subagent, or swarm worker they started is still running, then carry on when it reports back. Such a pause is not the end of the task: VS Code is only restored when no background work is pending (or immediately when Antigravity asks a question via `ask_question`). If background work never reports back (a dev server, for example), VS Code is restored once the session has been quiet for 3 minutes. Background-task notifications are not treated as prompts, and subagents are ignored.

## How to Use

1. Run `PromptAndDip.exe`.
2. Toggle your desired options; settings are saved automatically.
3. Close the window to keep it running in the system tray.
4. Right-click the tray icon to toggle features or select **Exit** to quit.

## VS Code Setup (optional)

Only needed for agents that are detected through notifications. Ensure notifications are sent to Windows:

1. Open VS Code settings (`Ctrl + ,`).
2. Search for `notifications.system`.
3. Enable **Notifications: System**.
