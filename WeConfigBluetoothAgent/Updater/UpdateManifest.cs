#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace WeConfigBluetoothAgent.Updater
{
    public class UpdateManifest
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = "";

        [JsonPropertyName("releaseNotes")]
        public string ReleaseNotes { get; set; } = "";

        [JsonPropertyName("publishedAt")]
        public DateTimeOffset? PublishedAt { get; set; }

        [JsonPropertyName("mandatory")]
        public bool Mandatory { get; set; }

        [JsonPropertyName("minSupportedVersion")]
        public string MinSupportedVersion { get; set; } = "";

        [JsonPropertyName("channel")]
        public string Channel { get; set; } = "stable";

        [JsonPropertyName("prerelease")]
        public bool Prerelease { get; set; }

        [JsonPropertyName("platforms")]
        public Dictionary<string, PlatformPackage> Platforms { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static string GetCurrentPlatformRid()
        {
            string os = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx"
                : "linux";

            string arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };

            return $"{os}-{arch}";
        }

        public PlatformPackage GetPackageForCurrentPlatform()
        {
            if (Platforms == null || Platforms.Count == 0)
            {
                return null;
            }

            string rid = GetCurrentPlatformRid();
            if (Platforms.TryGetValue(rid, out var exact))
            {
                return exact;
            }

            // Fallback for Windows x64 when running under WOW64/emulation
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && Platforms.TryGetValue("win-x64", out var winFallback))
            {
                return winFallback;
            }

            return null;
        }
    }

    public class PlatformPackage
    {
        [JsonPropertyName("url")]
        public string Url { get; set; } = "";

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = "";

        [JsonPropertyName("size")]
        public long Size { get; set; }

        [JsonPropertyName("signature")]
        public string Signature { get; set; } = "";
    }
}
