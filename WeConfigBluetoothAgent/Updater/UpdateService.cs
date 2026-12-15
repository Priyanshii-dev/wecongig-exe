#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WeConfigBluetoothAgent.Updater
{
    public class UpdateCheckResult
    {
        public bool Success { get; set; }
        public bool UpdateAvailable { get; set; }
        public UpdateManifest Manifest { get; set; }
        public PlatformPackage Package { get; set; }
        public string ErrorMessage { get; set; } = "";
    }

    /// <summary>
    /// Handles secure update discovery, download with progress/resume,
    /// SHA-256 + optional RSA signature verification, atomic swap with rollback,
    /// and safe background restart without interrupting Bluetooth operations.
    /// </summary>
    public class UpdateService : IDisposable
    {
        private readonly string _appDataFolder;
        private readonly string _targetExePath;
        private readonly string _currentVersion;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly bool _allowHttpForTesting;
        private readonly object _stateLock = new();
        private readonly SemaphoreSlim _updateMutex = new(1, 1);

        public UpdateConfig Config { get; private set; }
        public UpdateState State { get; private set; }

        public event Action<UpdateState> OnStateChanged;

        public UpdateService(
            string appDataFolder,
            string targetExePath,
            string currentVersion,
            HttpClient httpClient = null,
            bool allowHttpForTesting = false)
        {
            _appDataFolder = appDataFolder;
            _targetExePath = targetExePath;
            _currentVersion = currentVersion;
            _allowHttpForTesting = allowHttpForTesting ||
                string.Equals(Environment.GetEnvironmentVariable("WEHEAR_ALLOW_HTTP_UPDATES"), "1", StringComparison.Ordinal);

            if (httpClient != null)
            {
                _httpClient = httpClient;
                _ownsHttpClient = false;
            }
            else
            {
                _httpClient = new HttpClient
                {
                    Timeout = TimeSpan.FromMinutes(10)
                };
                _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd($"WeHearDiagnostic/{currentVersion}");
                _ownsHttpClient = true;
            }

            Config = UpdateConfig.LoadOrCreate(_appDataFolder);
            State = UpdateState.Load(_appDataFolder, _currentVersion);
        }

        public void ReloadConfig()
        {
            Config = UpdateConfig.LoadOrCreate(_appDataFolder);
        }

        public void CompletePendingUpdateOnStartup(string[] args)
        {
            try
            {
                // Clean up leftover .old executables from previous swap once old process has exited.
                if (Directory.Exists(_appDataFolder))
                {
                    foreach (string oldFile in Directory.GetFiles(_appDataFolder, "*.old"))
                    {
                        try { File.Delete(oldFile); } catch { }
                    }
                }

                string updatedFrom = null;
                if (args != null)
                {
                    for (int i = 0; i < args.Length - 1; i++)
                    {
                        if (string.Equals(args[i], "--updated-from", StringComparison.OrdinalIgnoreCase))
                        {
                            updatedFrom = args[i + 1];
                            break;
                        }
                    }
                }

                if (!string.IsNullOrEmpty(updatedFrom) || State.Status == UpdateStatus.RestartRequired)
                {
                    UpdateStateSnapshot(s =>
                    {
                        s.Status = UpdateStatus.Updated;
                        s.CurrentVersion = _currentVersion;
                        s.PreviousVersion = !string.IsNullOrEmpty(updatedFrom) ? updatedFrom : s.PreviousVersion;
                        s.LastUpdatedAt = DateTimeOffset.UtcNow;
                        s.DownloadProgressPercent = 100;
                        s.LastError = "";
                        s.Message = $"Successfully updated to v{_currentVersion}.";
                    });
                    Log($"Update completed successfully: v{State.PreviousVersion} -> v{_currentVersion}");
                }
            }
            catch (Exception ex)
            {
                Log($"Startup update cleanup warning: {ex.Message}");
            }
        }

        public async Task RunBackgroundUpdateLoopAsync(
            Func<bool> isBusyCallback,
            Action<string> requestRestartCallback,
            CancellationToken cancellationToken)
        {
            if (!Config.Enabled)
            {
                Log("Automatic updates are disabled in update-config.json.");
                return;
            }

            // Initial check shortly after startup.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
                await CheckDownloadAndApplyIfReadyAsync(isBusyCallback, requestRestartCallback, cancellationToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Log($"Initial update check failed: {ex.Message}");
            }

            using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Config.CheckIntervalMinutes));
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(cancellationToken))
                    {
                        break;
                    }

                    ReloadConfig();
                    if (!Config.Enabled) continue;

                    await CheckDownloadAndApplyIfReadyAsync(isBusyCallback, requestRestartCallback, cancellationToken);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Log($"Periodic update check failed: {ex.Message}");
                }
            }
        }

        public async Task<bool> CheckDownloadAndApplyIfReadyAsync(
            Func<bool> isBusyCallback,
            Action<string> requestRestartCallback,
            CancellationToken cancellationToken = default)
        {
            if (!await _updateMutex.WaitAsync(0, cancellationToken))
            {
                return false;
            }

            try
            {
                var check = await CheckForUpdatesAsync(cancellationToken);
                if (!check.Success || !check.UpdateAvailable)
                {
                    return false;
                }

                if (!Config.AutoDownload)
                {
                    Log($"Update v{check.Manifest.Version} available (AutoDownload disabled).");
                    return false;
                }

                string stagedExe = await DownloadAndVerifyUpdateAsync(check.Manifest, check.Package, cancellationToken);
                if (string.IsNullOrEmpty(stagedExe))
                {
                    return false;
                }

                if (!Config.AutoInstall)
                {
                    Log($"Update v{check.Manifest.Version} downloaded and verified (AutoInstall disabled).");
                    return false;
                }

                // Never interrupt an active Bluetooth diagnostic session.
                if (isBusyCallback != null && isBusyCallback())
                {
                    Log($"Deferring installation of v{check.Manifest.Version} while Bluetooth diagnostic is active.");
                    return false;
                }

                if (!InstallStagedUpdate(stagedExe, check.Manifest.Version, check.Package.Sha256))
                {
                    return false;
                }

                Log($"Restarting agent into v{check.Manifest.Version}...");
                requestRestartCallback?.Invoke(check.Manifest.Version);
                return true;
            }
            finally
            {
                _updateMutex.Release();
            }
        }

        public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
        {
            ReloadConfig();
            var result = new UpdateCheckResult();

            if (string.IsNullOrWhiteSpace(Config.ManifestUrl))
            {
                result.ErrorMessage = "Update manifest URL is not configured.";
                SetFailed(result.ErrorMessage);
                return result;
            }

            if (!IsSecureUrl(Config.ManifestUrl))
            {
                result.ErrorMessage = $"Insecure update manifest URL rejected (HTTPS required): {Config.ManifestUrl}";
                SetFailed(result.ErrorMessage);
                return result;
            }

            UpdateStateSnapshot(s =>
            {
                s.Status = UpdateStatus.Checking;
                s.LastError = "";
                s.Message = "Checking for updates...";
            });

            try
            {
                using var response = await _httpClient.GetAsync(Config.ManifestUrl, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    result.ErrorMessage = $"Update server returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                string json = await response.Content.ReadAsStringAsync(cancellationToken);
                var manifest = JsonSerializer.Deserialize<UpdateManifest>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (manifest == null || string.IsNullOrWhiteSpace(manifest.Version))
                {
                    result.ErrorMessage = "Invalid update manifest: missing version.";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                if (manifest.Prerelease && !Config.AllowPrerelease)
                {
                    result.Success = true;
                    result.UpdateAvailable = false;
                    UpdateStateSnapshot(s =>
                    {
                        s.Status = UpdateStatus.UpToDate;
                        s.LastCheckedAt = DateTimeOffset.UtcNow;
                        s.Message = $"Agent v{_currentVersion} is up to date (prerelease skipped).";
                    });
                    return result;
                }

                if (!string.IsNullOrWhiteSpace(manifest.MinSupportedVersion) &&
                    CompareSemanticVersions(_currentVersion, manifest.MinSupportedVersion) < 0)
                {
                    result.ErrorMessage = $"Current version v{_currentVersion} is below minimum auto-update version v{manifest.MinSupportedVersion}.";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                int cmp = CompareSemanticVersions(manifest.Version, _currentVersion);
                if (cmp <= 0)
                {
                    result.Success = true;
                    result.UpdateAvailable = false;
                    result.Manifest = manifest;
                    UpdateStateSnapshot(s =>
                    {
                        s.Status = UpdateStatus.UpToDate;
                        s.LastCheckedAt = DateTimeOffset.UtcNow;
                        s.AvailableVersion = manifest.Version;
                        s.Message = $"Agent v{_currentVersion} is up to date.";
                    });
                    return result;
                }

                var package = manifest.GetPackageForCurrentPlatform();
                if (package == null || string.IsNullOrWhiteSpace(package.Url))
                {
                    result.ErrorMessage = $"No compatible package found for platform {UpdateManifest.GetCurrentPlatformRid()}.";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                if (!IsSecureUrl(package.Url))
                {
                    result.ErrorMessage = $"Insecure package download URL rejected (HTTPS required): {package.Url}";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                if (!IsValidSha256Hex(package.Sha256))
                {
                    result.ErrorMessage = "Update manifest package is missing a valid SHA-256 checksum.";
                    SetFailed(result.ErrorMessage);
                    return result;
                }

                result.Success = true;
                result.UpdateAvailable = true;
                result.Manifest = manifest;
                result.Package = package;

                UpdateStateSnapshot(s =>
                {
                    s.Status = UpdateStatus.UpdateAvailable;
                    s.LastCheckedAt = DateTimeOffset.UtcNow;
                    s.AvailableVersion = manifest.Version;
                    s.ReleaseNotes = manifest.ReleaseNotes ?? "";
                    s.TotalBytes = package.Size;
                    s.DownloadProgressPercent = 0;
                    s.BytesDownloaded = 0;
                    s.LastError = "";
                    s.Message = $"Update v{manifest.Version} is available.";
                });

                Log($"Update available: v{_currentVersion} -> v{manifest.Version}");
                return result;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.ErrorMessage = $"Update check failed: {ex.Message}";
                SetFailed(result.ErrorMessage);
                return result;
            }
        }

        public async Task<string> DownloadAndVerifyUpdateAsync(
            UpdateManifest manifest,
            PlatformPackage package,
            CancellationToken cancellationToken = default)
        {
            string stagingDir = Path.Combine(_appDataFolder, "updates", "staging", manifest.Version);
            Directory.CreateDirectory(stagingDir);

            string stagedExePath = Path.Combine(stagingDir, "WeHearDiagnostic.exe");
            string partPath = stagedExePath + ".part";

            // If already downloaded & verified, reuse it.
            if (File.Exists(stagedExePath) && VerifyFileHashAndSignature(stagedExePath, package, out _))
            {
                return stagedExePath;
            }

            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    UpdateStateSnapshot(s =>
                    {
                        s.Status = UpdateStatus.Downloading;
                        s.LastError = "";
                        s.Message = $"Downloading v{manifest.Version} (attempt {attempt}/{maxAttempts})...";
                    });

                    long existingLength = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
                    using var request = new HttpRequestMessage(HttpMethod.Get, package.Url);
                    if (existingLength > 0)
                    {
                        request.Headers.Range = new RangeHeaderValue(existingLength, null);
                    }

                    using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                    {
                        // Existing partial file is larger or invalid; restart from scratch.
                        try { File.Delete(partPath); } catch { }
                        existingLength = 0;
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"Download failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                    }

                    bool isResuming = response.StatusCode == HttpStatusCode.PartialContent && existingLength > 0;
                    if (!isResuming)
                    {
                        existingLength = 0;
                    }

                    long? contentLength = response.Content.Headers.ContentLength;
                    long totalBytes = package.Size > 0
                        ? package.Size
                        : (contentLength.HasValue ? existingLength + contentLength.Value : 0);

                    using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken))
                    using (var fileStream = new FileStream(
                        partPath,
                        isResuming ? FileMode.Append : FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 81920,
                        useAsync: true))
                    {
                        byte[] buffer = new byte[81920];
                        long bytesDownloaded = existingLength;
                        int lastReportedPercent = -1;
                        int read;

                        while ((read = await remoteStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            bytesDownloaded += read;

                            double percent = totalBytes > 0
                                ? Math.Min(100.0, Math.Round(bytesDownloaded * 100.0 / totalBytes, 1))
                                : 0;

                            int wholePercent = (int)percent;
                            if (wholePercent != lastReportedPercent || bytesDownloaded == totalBytes)
                            {
                                lastReportedPercent = wholePercent;
                                UpdateStateSnapshot(s =>
                                {
                                    s.Status = UpdateStatus.Downloading;
                                    s.BytesDownloaded = bytesDownloaded;
                                    s.TotalBytes = totalBytes;
                                    s.DownloadProgressPercent = percent;
                                    s.Message = totalBytes > 0
                                        ? $"Downloading v{manifest.Version}: {percent:F0}%"
                                        : $"Downloading v{manifest.Version}: {bytesDownloaded / 1024} KB";
                                });
                            }
                        }

                        await fileStream.FlushAsync(cancellationToken);
                    }

                    // Verify size, SHA-256, and optional RSA signature before promoting .part -> .exe.
                    UpdateStateSnapshot(s =>
                    {
                        s.Status = UpdateStatus.Verifying;
                        s.Message = $"Verifying integrity of v{manifest.Version}...";
                    });

                    if (package.Size > 0 && new FileInfo(partPath).Length != package.Size)
                    {
                        SafeDeleteFile(partPath);
                        SetFailed($"Downloaded file size mismatch for v{manifest.Version}.");
                        return null;
                    }

                    if (!VerifyFileHashAndSignature(partPath, package, out string verifyError))
                    {
                        SafeDeleteFile(partPath);
                        SetFailed(verifyError);
                        Log($"SECURITY: Rejected update package v{manifest.Version}: {verifyError}");
                        return null;
                    }

                    File.Move(partPath, stagedExePath, overwrite: true);
                    Log($"Update v{manifest.Version} downloaded and verified.");
                    return stagedExePath;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log($"Download attempt {attempt} failed: {ex.Message}");
                    if (attempt == maxAttempts)
                    {
                        SetFailed($"Failed to download update v{manifest.Version}: {ex.Message}");
                        return null;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken);
                }
            }

            return null;
        }

        public bool VerifyFileHashAndSignature(string filePath, PlatformPackage package, out string error)
        {
            error = "";
            if (!File.Exists(filePath))
            {
                error = "Staged update file not found.";
                return false;
            }

            if (!IsValidSha256Hex(package.Sha256))
            {
                error = "Manifest SHA-256 checksum is missing or malformed.";
                return false;
            }

            byte[] expectedHash = Convert.FromHexString(package.Sha256.Trim());
            byte[] actualHash;
            using (var stream = File.OpenRead(filePath))
            {
                actualHash = SHA256.HashData(stream);
            }

            if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
            {
                error = $"SHA-256 checksum mismatch. Expected {package.Sha256}, got {Convert.ToHexString(actualHash).ToLowerInvariant()}.";
                return false;
            }

            bool signatureRequired = Config.RequireSignature || !string.IsNullOrWhiteSpace(Config.PublicKeyPem);
            if (signatureRequired)
            {
                if (string.IsNullOrWhiteSpace(Config.PublicKeyPem))
                {
                    error = "Signature verification is required, but no PublicKeyPem is configured.";
                    return false;
                }

                if (string.IsNullOrWhiteSpace(package.Signature))
                {
                    error = "Update package is missing a cryptographic signature.";
                    return false;
                }

                try
                {
                    byte[] signatureBytes = Convert.FromBase64String(package.Signature.Trim());
                    using var rsa = RSA.Create();
                    rsa.ImportFromPem(Config.PublicKeyPem);
                    using var stream = File.OpenRead(filePath);
                    bool valid = rsa.VerifyData(stream, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    if (!valid)
                    {
                        error = "RSA-SHA256 signature verification failed.";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    error = $"Signature verification error: {ex.Message}";
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Atomically swaps the running executable with the verified staged executable,
        /// keeping a backup and rolling back automatically if any step fails.
        /// </summary>
        public bool InstallStagedUpdate(string stagedExePath, string newVersion, string expectedSha256)
        {
            string oldSwapPath = $"{_targetExePath}.{DateTime.UtcNow.Ticks}.old";
            string backupDir = Path.Combine(_appDataFolder, "updates", "backup");
            string backupPath = Path.Combine(backupDir, $"WeHearDiagnostic.{_currentVersion}.bak");

            try
            {
                if (!File.Exists(stagedExePath))
                {
                    SetFailed("Staged update executable does not exist.");
                    return false;
                }

                // Re-verify SHA-256 right before installation to prevent TOCTOU tampering.
                if (!VerifySha256Only(stagedExePath, expectedSha256))
                {
                    SetFailed("Staged update failed pre-install integrity check.");
                    return false;
                }

                UpdateStateSnapshot(s =>
                {
                    s.Status = UpdateStatus.Installing;
                    s.Message = $"Installing update v{newVersion}...";
                });

                Directory.CreateDirectory(Path.GetDirectoryName(_targetExePath)!);
                Directory.CreateDirectory(backupDir);

                if (File.Exists(_targetExePath))
                {
                    File.Copy(_targetExePath, backupPath, overwrite: true);
                    // Windows permits renaming a running .exe, allowing safe atomic replacement.
                    File.Move(_targetExePath, oldSwapPath, overwrite: true);
                }

                File.Copy(stagedExePath, _targetExePath, overwrite: true);

                // Verify the installed binary on disk matches the expected hash.
                if (!VerifySha256Only(_targetExePath, expectedSha256))
                {
                    throw new IOException("Installed executable failed post-copy SHA-256 verification.");
                }

                UpdateStateSnapshot(s =>
                {
                    s.Status = UpdateStatus.RestartRequired;
                    s.PreviousVersion = _currentVersion;
                    s.AvailableVersion = newVersion;
                    s.LastUpdatedAt = DateTimeOffset.UtcNow;
                    s.LastError = "";
                    s.Message = $"Update v{newVersion} installed. Restarting...";
                });

                Log($"Installed v{newVersion} to {_targetExePath} (backup at {backupPath}).");
                return true;
            }
            catch (Exception ex)
            {
                Log($"Installation failed, initiating rollback: {ex.Message}");
                Rollback(_targetExePath, oldSwapPath, backupPath);
                SetFailed($"Update installation failed and was rolled back: {ex.Message}");
                return false;
            }
        }

        public static void LaunchUpdatedProcess(string targetExePath, string previousVersion, string[] extraArgs = null)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = targetExePath,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            startInfo.ArgumentList.Add("--updated-from");
            startInfo.ArgumentList.Add(previousVersion);

            if (extraArgs != null)
            {
                foreach (string arg in extraArgs)
                {
                    if (!string.IsNullOrWhiteSpace(arg))
                    {
                        startInfo.ArgumentList.Add(arg);
                    }
                }
            }

            Process.Start(startInfo);
        }

        private static void Rollback(string targetExePath, string oldSwapPath, string backupPath)
        {
            try
            {
                if (File.Exists(oldSwapPath))
                {
                    SafeDeleteFile(targetExePath);
                    File.Move(oldSwapPath, targetExePath, overwrite: true);
                    return;
                }

                if (File.Exists(backupPath))
                {
                    File.Copy(backupPath, targetExePath, overwrite: true);
                }
            }
            catch { }
        }

        private static bool VerifySha256Only(string filePath, string expectedSha256Hex)
        {
            if (!IsValidSha256Hex(expectedSha256Hex) || !File.Exists(filePath)) return false;
            byte[] expected = Convert.FromHexString(expectedSha256Hex.Trim());
            using var stream = File.OpenRead(filePath);
            byte[] actual = SHA256.HashData(stream);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }

        public static int CompareSemanticVersions(string v1, string v2)
        {
            if (string.Equals(v1, v2, StringComparison.OrdinalIgnoreCase)) return 0;

            static (Version core, string pre) Parse(string v)
            {
                string clean = (v ?? "").Trim().TrimStart('v', 'V');
                int dash = clean.IndexOf('-');
                string corePart = dash >= 0 ? clean.Substring(0, dash) : clean;
                string prePart = dash >= 0 ? clean.Substring(dash + 1) : "";
                if (!Version.TryParse(corePart, out var ver))
                {
                    ver = new Version(0, 0, 0);
                }
                return (new Version(
                    Math.Max(0, ver.Major),
                    Math.Max(0, ver.Minor),
                    Math.Max(0, ver.Build)), prePart);
            }

            var p1 = Parse(v1);
            var p2 = Parse(v2);

            int coreCmp = p1.core.CompareTo(p2.core);
            if (coreCmp != 0) return coreCmp;

            // Stable (empty prerelease) > prerelease
            if (string.IsNullOrEmpty(p1.pre) && !string.IsNullOrEmpty(p2.pre)) return 1;
            if (!string.IsNullOrEmpty(p1.pre) && string.IsNullOrEmpty(p2.pre)) return -1;
            return string.Compare(p1.pre, p2.pre, StringComparison.OrdinalIgnoreCase);
        }

        private bool IsSecureUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return true;
            if (_allowHttpForTesting && uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool IsValidSha256Hex(string hex)
        {
            if (string.IsNullOrWhiteSpace(hex)) return false;
            string trimmed = hex.Trim();
            if (trimmed.Length != 64) return false;
            foreach (char c in trimmed)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex) return false;
            }
            return true;
        }

        private void SetFailed(string message)
        {
            UpdateStateSnapshot(s =>
            {
                s.Status = UpdateStatus.Failed;
                s.LastError = message;
                s.Message = message;
            });
            Log($"Update error: {message}");
        }

        private void UpdateStateSnapshot(Action<UpdateState> mutate)
        {
            UpdateState snapshot;
            lock (_stateLock)
            {
                mutate(State);
                State.CurrentVersion = _currentVersion;
                State.Save(_appDataFolder);
                snapshot = State;
            }
            OnStateChanged?.Invoke(snapshot);
        }

        private static void SafeDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private void Log(string message)
        {
            try
            {
                Directory.CreateDirectory(_appDataFolder);
                string logPath = Path.Combine(_appDataFolder, "updater.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 1024 * 1024)
                {
                    string rotated = logPath + ".old";
                    SafeDeleteFile(rotated);
                    File.Move(logPath, rotated);
                }
                File.AppendAllText(logPath, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] {message}{Environment.NewLine}");
            }
            catch { }
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
            _updateMutex.Dispose();
        }
    }
}
