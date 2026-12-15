#nullable disable
using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace WeConfigBluetoothAgent.Updater
{
    /// <summary>
    /// Persistent configuration for the automatic update system.
    /// Stored in %LocalAppData%\WeHearAgent\update-config.json so user preferences
    /// survive application updates.
    /// </summary>
    public class UpdateConfig
    {
        public const string DefaultManifestUrl = "https://github.com/Priyanshii-dev/wecongig-exe/releases/latest/download/update-manifest.json";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>Master switch to enable or disable automatic update checks.</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Automatically download verified updates when available.</summary>
        public bool AutoDownload { get; set; } = true;

        /// <summary>Automatically install downloaded updates and restart when idle.</summary>
        public bool AutoInstall { get; set; } = true;

        /// <summary>HTTPS URL to the JSON update manifest (e.g., GitHub Releases or dedicated server).</summary>
        public string ManifestUrl { get; set; } = DefaultManifestUrl;

        /// <summary>How often to check for updates while running in the background (in minutes).</summary>
        public int CheckIntervalMinutes { get; set; } = 240;

        /// <summary>Release channel (e.g., "stable", "beta").</summary>
        public string Channel { get; set; } = "stable";

        /// <summary>Whether pre-release versions are eligible for installation.</summary>
        public bool AllowPrerelease { get; set; } = false;

        /// <summary>
        /// When true (or when PublicKeyPem is set), updates must pass RSA-SHA256 signature verification
        /// in addition to mandatory SHA-256 hash verification.
        /// </summary>
        public bool RequireSignature { get; set; } = false;

        /// <summary>Optional PEM-encoded RSA public key used to verify update package signatures.</summary>
        public string PublicKeyPem { get; set; } = null;

        /// <summary>Whether to surface update notifications / status to the user.</summary>
        public bool NotifyUser { get; set; } = true;

        public static string GetConfigPath(string appDataFolder) =>
            Path.Combine(appDataFolder, "update-config.json");

        public static UpdateConfig LoadOrCreate(string appDataFolder)
        {
            string configPath = GetConfigPath(appDataFolder);
            UpdateConfig config = null;

            try
            {
                if (File.Exists(configPath))
                {
                    string json = File.ReadAllText(configPath);
                    config = JsonSerializer.Deserialize<UpdateConfig>(json, JsonOptions);
                }
            }
            catch
            {
                // Fall back to defaults if config file is corrupted; do not crash the agent.
            }

            if (config == null)
            {
                config = new UpdateConfig();
                config.Save(appDataFolder);
            }

            // Allow environment variable override without mutating persisted user config.
            string envUrl = Environment.GetEnvironmentVariable("WEHEAR_UPDATE_MANIFEST_URL");
            if (!string.IsNullOrWhiteSpace(envUrl))
            {
                config.ManifestUrl = envUrl.Trim();
            }

            if (config.CheckIntervalMinutes < 5)
            {
                config.CheckIntervalMinutes = 5;
            }

            return config;
        }

        public void Save(string appDataFolder)
        {
            try
            {
                Directory.CreateDirectory(appDataFolder);
                string configPath = GetConfigPath(appDataFolder);
                string tempPath = configPath + ".tmp";
                string json = JsonSerializer.Serialize(this, JsonOptions);
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, configPath, overwrite: true);
            }
            catch
            {
                // Non-fatal: config persistence failure should not block Bluetooth diagnostics.
            }
        }
    }
}
