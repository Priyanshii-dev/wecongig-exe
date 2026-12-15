#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using WeConfigBluetoothAgent.Updater;
using Xunit;

namespace WeConfigBluetoothAgent.Tests
{
    public class UpdateServiceTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly string _appDataDir;
        private readonly string _targetExePath;

        public UpdateServiceTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "WeHearUpdaterTests_" + Guid.NewGuid().ToString("N"));
            _appDataDir = Path.Combine(_tempRoot, "WeHearAgent");
            _targetExePath = Path.Combine(_appDataDir, "WeHearDiagnostic.exe");
            Directory.CreateDirectory(_appDataDir);
            File.WriteAllBytes(_targetExePath, Encoding.UTF8.GetBytes("OLD_BINARY_V2_2_7"));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); } catch { }
        }

        [Fact]
        public void CompareSemanticVersions_OrdersCorrectly()
        {
            Assert.True(UpdateService.CompareSemanticVersions("2.2.8", "2.2.7") > 0);
            Assert.True(UpdateService.CompareSemanticVersions("2.3.0", "2.2.9") > 0);
            Assert.True(UpdateService.CompareSemanticVersions("2.2.7", "2.2.7") == 0);
            Assert.True(UpdateService.CompareSemanticVersions("2.2.7", "2.2.8") < 0);
            Assert.True(UpdateService.CompareSemanticVersions("2.2.8", "2.2.8-beta") > 0);
            Assert.True(UpdateService.CompareSemanticVersions("v2.2.8", "2.2.7") > 0);
        }

        [Fact]
        public async Task CheckForUpdates_RejectsInsecureHttpUrl_ByDefault()
        {
            var config = new UpdateConfig
            {
                ManifestUrl = "http://example.com/update-manifest.json"
            };
            config.Save(_appDataDir);

            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: false);
            var check = await service.CheckForUpdatesAsync();

            Assert.False(check.Success);
            Assert.Contains("HTTPS required", check.ErrorMessage);
            Assert.Equal(UpdateStatus.Failed, service.State.Status);
        }

        [Fact]
        public async Task FullUpdateLifecycle_CheckDownloadVerifyInstallAndPreserveUserData()
        {
            byte[] newBinaryBytes = Encoding.UTF8.GetBytes("NEW_VERIFIED_BINARY_V2_2_8_PAYLOAD_" + new string('X', 4096));
            string newSha256 = Convert.ToHexString(SHA256.HashData(newBinaryBytes)).ToLowerInvariant();

            // Generate RSA key pair to test signature verification end-to-end
            using var rsa = RSA.Create(2048);
            string publicKeyPem = rsa.ExportSubjectPublicKeyInfoPem();
            string signature = Convert.ToBase64String(
                rsa.SignData(newBinaryBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

            // Create existing user data that must be preserved across updates
            string userSettingsFile = Path.Combine(_appDataDir, "bluetooth-profiles.json");
            File.WriteAllText(userSettingsFile, "{\"preferredSide\":\"Left\"}");

            using var server = StartTestServer(ctx =>
            {
                if (ctx.Request.Url!.AbsolutePath == "/update-manifest.json")
                {
                    var manifest = new
                    {
                        version = "2.2.8",
                        releaseNotes = "Auto-update test release",
                        channel = "stable",
                        platforms = new Dictionary<string, object>
                        {
                            [UpdateManifest.GetCurrentPlatformRid()] = new
                            {
                                url = $"{ctx.BaseUrl}/WeHearDiagnostic.exe",
                                sha256 = newSha256,
                                size = newBinaryBytes.Length,
                                signature = signature
                            }
                        }
                    };
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = jsonBytes.Length;
                    ctx.Response.OutputStream.Write(jsonBytes, 0, jsonBytes.Length);
                }
                else if (ctx.Request.Url.AbsolutePath == "/WeHearDiagnostic.exe")
                {
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.ContentLength64 = newBinaryBytes.Length;
                    ctx.Response.OutputStream.Write(newBinaryBytes, 0, newBinaryBytes.Length);
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }
            });

            var config = new UpdateConfig
            {
                ManifestUrl = $"{server.BaseUrl}/update-manifest.json",
                RequireSignature = true,
                PublicKeyPem = publicKeyPem
            };
            config.Save(_appDataDir);

            var observedStatuses = new List<UpdateStatus>();
            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: true);
            service.OnStateChanged += s => observedStatuses.Add(s.Status);

            bool restartRequested = false;
            string restartedVersion = "";

            bool applied = await service.CheckDownloadAndApplyIfReadyAsync(
                isBusyCallback: () => false,
                requestRestartCallback: v =>
                {
                    restartRequested = true;
                    restartedVersion = v;
                });

            Assert.True(applied);
            Assert.True(restartRequested);
            Assert.Equal("2.2.8", restartedVersion);
            Assert.Equal(UpdateStatus.RestartRequired, service.State.Status);
            Assert.Equal(100, service.State.DownloadProgressPercent);
            Assert.Equal(newBinaryBytes, File.ReadAllBytes(_targetExePath));

            // Verify user data and config are preserved
            Assert.True(File.Exists(userSettingsFile));
            Assert.Equal("{\"preferredSide\":\"Left\"}", File.ReadAllText(userSettingsFile));
            Assert.True(File.Exists(UpdateConfig.GetConfigPath(_appDataDir)));

            // Verify status progression included Checking, UpdateAvailable, Downloading, Verifying, Installing, RestartRequired
            Assert.Contains(UpdateStatus.Checking, observedStatuses);
            Assert.Contains(UpdateStatus.UpdateAvailable, observedStatuses);
            Assert.Contains(UpdateStatus.Downloading, observedStatuses);
            Assert.Contains(UpdateStatus.Verifying, observedStatuses);
            Assert.Contains(UpdateStatus.Installing, observedStatuses);

            // Simulate new process startup cleanup
            using var newService = new UpdateService(_appDataDir, _targetExePath, "2.2.8", allowHttpForTesting: true);
            newService.CompletePendingUpdateOnStartup(new[] { "--updated-from", "2.2.7" });
            Assert.Equal(UpdateStatus.Updated, newService.State.Status);
            Assert.Equal("2.2.7", newService.State.PreviousVersion);
            Assert.Empty(Directory.GetFiles(_appDataDir, "*.old"));
        }

        [Fact]
        public async Task InvalidHashPackage_IsRejectedAndDeleted_OriginalPreserved()
        {
            byte[] originalBytes = File.ReadAllBytes(_targetExePath);
            byte[] tamperedBytes = Encoding.UTF8.GetBytes("TAMPERED_MALICIOUS_BINARY");
            string wrongSha256 = new string('a', 64);

            using var server = StartTestServer(ctx =>
            {
                if (ctx.Request.Url!.AbsolutePath == "/update-manifest.json")
                {
                    var manifest = new
                    {
                        version = "2.2.8",
                        platforms = new Dictionary<string, object>
                        {
                            [UpdateManifest.GetCurrentPlatformRid()] = new
                            {
                                url = $"{ctx.BaseUrl}/WeHearDiagnostic.exe",
                                sha256 = wrongSha256,
                                size = tamperedBytes.Length
                            }
                        }
                    };
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    ctx.Response.OutputStream.Write(jsonBytes, 0, jsonBytes.Length);
                }
                else if (ctx.Request.Url.AbsolutePath == "/WeHearDiagnostic.exe")
                {
                    ctx.Response.OutputStream.Write(tamperedBytes, 0, tamperedBytes.Length);
                }
            });

            new UpdateConfig { ManifestUrl = $"{server.BaseUrl}/update-manifest.json" }.Save(_appDataDir);
            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: true);

            bool applied = await service.CheckDownloadAndApplyIfReadyAsync(() => false, _ => { });

            Assert.False(applied);
            Assert.Equal(UpdateStatus.Failed, service.State.Status);
            Assert.Contains("checksum mismatch", service.State.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(originalBytes, File.ReadAllBytes(_targetExePath));

            string stagedExe = Path.Combine(_appDataDir, "updates", "staging", "2.2.8", "WeHearDiagnostic.exe");
            Assert.False(File.Exists(stagedExe));
            Assert.False(File.Exists(stagedExe + ".part"));
        }

        [Fact]
        public async Task FailedDownload_HandlesHttpErrorsGracefully()
        {
            byte[] originalBytes = File.ReadAllBytes(_targetExePath);

            using var server = StartTestServer(ctx =>
            {
                if (ctx.Request.Url!.AbsolutePath == "/update-manifest.json")
                {
                    var manifest = new
                    {
                        version = "2.2.8",
                        platforms = new Dictionary<string, object>
                        {
                            [UpdateManifest.GetCurrentPlatformRid()] = new
                            {
                                url = $"{ctx.BaseUrl}/WeHearDiagnostic.exe",
                                sha256 = new string('b', 64),
                                size = 100
                            }
                        }
                    };
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    ctx.Response.OutputStream.Write(jsonBytes, 0, jsonBytes.Length);
                }
                else
                {
                    ctx.Response.StatusCode = 500;
                }
            });

            new UpdateConfig { ManifestUrl = $"{server.BaseUrl}/update-manifest.json" }.Save(_appDataDir);
            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: true);

            bool applied = await service.CheckDownloadAndApplyIfReadyAsync(() => false, _ => { });

            Assert.False(applied);
            Assert.Equal(UpdateStatus.Failed, service.State.Status);
            Assert.Equal(originalBytes, File.ReadAllBytes(_targetExePath));
        }

        [Fact]
        public void InstallStagedUpdate_RollsBackWhenPreInstallVerificationFails()
        {
            byte[] originalBytes = File.ReadAllBytes(_targetExePath);
            string fakeStaged = Path.Combine(_tempRoot, "fake.exe");
            File.WriteAllBytes(fakeStaged, Encoding.UTF8.GetBytes("CORRUPTED"));

            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: true);
            bool installed = service.InstallStagedUpdate(fakeStaged, "2.2.8", new string('c', 64));

            Assert.False(installed);
            Assert.Equal(UpdateStatus.Failed, service.State.Status);
            Assert.Equal(originalBytes, File.ReadAllBytes(_targetExePath));
        }

        [Fact]
        public async Task BusyBluetoothDiagnostic_DefersInstallation()
        {
            byte[] newBinaryBytes = Encoding.UTF8.GetBytes("NEW_BINARY_V2_2_8");
            string newSha256 = Convert.ToHexString(SHA256.HashData(newBinaryBytes)).ToLowerInvariant();
            byte[] originalBytes = File.ReadAllBytes(_targetExePath);

            using var server = StartTestServer(ctx =>
            {
                if (ctx.Request.Url!.AbsolutePath == "/update-manifest.json")
                {
                    var manifest = new
                    {
                        version = "2.2.8",
                        platforms = new Dictionary<string, object>
                        {
                            [UpdateManifest.GetCurrentPlatformRid()] = new
                            {
                                url = $"{ctx.BaseUrl}/WeHearDiagnostic.exe",
                                sha256 = newSha256,
                                size = newBinaryBytes.Length
                            }
                        }
                    };
                    byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest));
                    ctx.Response.OutputStream.Write(jsonBytes, 0, jsonBytes.Length);
                }
                else
                {
                    ctx.Response.OutputStream.Write(newBinaryBytes, 0, newBinaryBytes.Length);
                }
            });

            new UpdateConfig { ManifestUrl = $"{server.BaseUrl}/update-manifest.json" }.Save(_appDataDir);
            using var service = new UpdateService(_appDataDir, _targetExePath, "2.2.7", allowHttpForTesting: true);

            // Simulate active Bluetooth diagnostic session
            bool applied = await service.CheckDownloadAndApplyIfReadyAsync(
                isBusyCallback: () => true,
                requestRestartCallback: _ => Assert.Fail("Should not restart while Bluetooth is busy"));

            Assert.False(applied);
            // Binary should not be swapped while busy, but staged exe should be ready
            Assert.Equal(originalBytes, File.ReadAllBytes(_targetExePath));
            Assert.True(File.Exists(Path.Combine(_appDataDir, "updates", "staging", "2.2.8", "WeHearDiagnostic.exe")));
        }

        private sealed class TestHttpServer : IDisposable
        {
            private readonly HttpListener _listener;
            public string BaseUrl { get; }

            public TestHttpServer(HttpListener listener, string baseUrl)
            {
                _listener = listener;
                BaseUrl = baseUrl;
            }

            public void Dispose()
            {
                try { _listener.Stop(); } catch { }
                try { _listener.Close(); } catch { }
            }
        }

        private sealed class ServerContext
        {
            public HttpListenerRequest Request { get; init; }
            public HttpListenerResponse Response { get; init; }
            public string BaseUrl { get; init; }
        }

        private static TestHttpServer StartTestServer(Action<ServerContext> handler)
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            string baseUrl = $"http://127.0.0.1:{port}";
            var listener = new HttpListener();
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();

            _ = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    try
                    {
                        var ctx = await listener.GetContextAsync();
                        try
                        {
                            handler(new ServerContext
                            {
                                Request = ctx.Request,
                                Response = ctx.Response,
                                BaseUrl = baseUrl
                            });
                        }
                        finally
                        {
                            ctx.Response.Close();
                        }
                    }
                    catch { break; }
                }
            });

            return new TestHttpServer(listener, baseUrl);
        }
    }
}
