#nullable disable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WeConfigBluetoothAgent.Updater
{
    public enum UpdateStatus
    {
        Idle,
        Checking,
        UpToDate,
        UpdateAvailable,
        Downloading,
        Verifying,
        Installing,
        RestartRequired,
        Updated,
        Failed
    }

    /// <summary>
    /// Persists and exposes the live update lifecycle state for UI/health-endpoint inspection
    /// and crash/restart recovery.
    /// </summary>
    public class UpdateState
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        public UpdateStatus Status { get; set; } = UpdateStatus.Idle;
        public string CurrentVersion { get; set; } = "";
        public string AvailableVersion { get; set; } = "";
        public string ReleaseNotes { get; set; } = "";
        public double DownloadProgressPercent { get; set; }
        public long BytesDownloaded { get; set; }
        public long TotalBytes { get; set; }
        public DateTimeOffset? LastCheckedAt { get; set; }
        public DateTimeOffset? LastUpdatedAt { get; set; }
        public string PreviousVersion { get; set; } = "";
        public string LastError { get; set; } = "";
        public string Message { get; set; } = "";

        public static string GetStatePath(string appDataFolder) =>
            Path.Combine(appDataFolder, "update-state.json");

        public static UpdateState Load(string appDataFolder, string currentVersion)
        {
            string statePath = GetStatePath(appDataFolder);
            UpdateState state = null;
            try
            {
                if (File.Exists(statePath))
                {
                    state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(statePath), JsonOptions);
                }
            }
            catch { }

            state ??= new UpdateState();
            state.CurrentVersion = currentVersion;
            return state;
        }

        public void Save(string appDataFolder)
        {
            try
            {
                Directory.CreateDirectory(appDataFolder);
                string statePath = GetStatePath(appDataFolder);
                string tempPath = statePath + ".tmp";
                File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
                File.Move(tempPath, statePath, overwrite: true);
            }
            catch { }
        }
    }
}
