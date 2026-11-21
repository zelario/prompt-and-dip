# Shameless Ahh

Automatically manages Visual Studio Code focus: minimizes VS Code when you send a prompt, and restores/maximizes it to full screen when a notification arrives.

## Features

- **Auto-Minimize on Prompt**: Detects when a prompt is sent in Antigravity or Claude Code and minimizes VS Code automatically so you can focus on other tasks.
- **Auto-Maximize on Notification**: Detects when VS Code notifications arrive and instantly restores and maximizes the window to full screen.
- **System Tray**: Sits quietly in the notification area. Closing the window minimizes to tray automatically.

## How to Use

1. Run `ShamelessAhh.exe`.
2. Configure your options (Auto-Focus, Auto-Minimize on prompt, Launch on startup) and click **Save Settings**.
3. Close the window to keep it running in the system tray.
4. To exit completely, click **Exit Application** or right-click the tray icon and select **Exit**.

## VS Code Setup

Ensure notifications are sent to Windows:

1. Open VS Code settings (`Ctrl + ,`).
2. Search for `notifications.system`.
3. Enable **Notifications: System**.
