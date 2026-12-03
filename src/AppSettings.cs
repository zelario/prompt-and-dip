using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace VSCodeFocusNotifier
{
    public class AppSettings
    {
        public bool AutoFocusEnabled { get; set; } = true;
        public bool AutoMinimizeOnPrompt { get; set; } = false;
        public bool StartWithWindows { get; set; } = false;

        private static readonly string ConfigDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PromptAndDip"
        );

        private static readonly string ConfigFilePath = Path.Combine(ConfigDirectory, "settings.json");

        public static AppSettings Load()
        {
            try
            {
                if (File.Exists(ConfigFilePath))
                {
                    string json = File.ReadAllText(ConfigFilePath);
                    var settings = JsonSerializer.Deserialize<AppSettings>(json);
                    if (settings != null) return settings;
                }
            }
            catch { }

            return new AppSettings();
        }

        public void Save()
        {
            try
            {
                if (!Directory.Exists(ConfigDirectory))
                {
                    Directory.CreateDirectory(ConfigDirectory);
                }

                // Write to a temporary file and swap it in, so a crash mid-write never leaves a corrupt settings file.
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                string tempPath = ConfigFilePath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, ConfigFilePath, overwrite: true);
                ApplyStartupRegistry(StartWithWindows);
            }
            catch { }
        }

        public static void ApplyStartupRegistry(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
                if (key != null)
                {
                    string appPath = Environment.ProcessPath ?? "";
                    if (enable && !string.IsNullOrEmpty(appPath))
                    {
                        key.SetValue("PromptAndDip", $"\"{appPath}\" --minimized");
                    }
                    else
                    {
                        key.DeleteValue("PromptAndDip", false);
                    }
                }
            }
            catch { }
        }
    }
}
