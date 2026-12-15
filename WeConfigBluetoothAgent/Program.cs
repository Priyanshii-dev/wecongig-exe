#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using WeConfigBluetoothAgent.Updater;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
// dotnet publish -c Release -f net8.0-windows10.0.19041.0 -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./publish
namespace WeConfigBluetoothAgent
{
    public class HearingAidDevice
    {
        public string Name { get; set; } = "Unknown";
        public string MacAddress { get; set; } = "";
        public string Side { get; set; } = "Unknown";
        public string DeviceType { get; set; } = "Unknown";
        public string ConnectionType { get; set; } = "BLE";
        public int Channels { get; set; } = 0;
        public bool IsConnected { get; set; }
    }

    public class BluetoothInfo
    {
        public string AdapterName { get; set; } = "Unknown";
        public string DeviceId { get; set; } = "";
        public string DriverProvider { get; set; } = "Unknown";
        public string DriverVersion { get; set; } = "Unknown";
        public string DriverDate { get; set; } = "Unknown";
        public int PnpStatusCode { get; set; } = -1;
        public int LmpVersion { get; set; } = -1;
        public string BluetoothVersion { get; set; } = "Unknown";
        public List<HearingAidDevice> ConnectedHearingAids { get; set; } = new();
    }

    public class DiagnosticResult
    {
        public string SessionId { get; set; } = "";
        public string CpuModel { get; set; } = "";
        public string OsVersion { get; set; } = "";
        public string SystemModel { get; set; } = "";
        public string TotalRam { get; set; } = "";
        public int Category { get; set; }
        public string Status { get; set; } = "evaluated";
        public string DiplomaticMessage { get; set; } = "";
        public string AgentVersion { get; set; } = Program_Silent.CURRENT_VERSION;
        public BluetoothInfo PrimaryAdapter { get; set; }
        public List<HearingAidDevice> ConnectedHearingAids { get; set; } = new();
        public List<string> EvaluationLogs { get; set; } = new();
    }

    class Program_Silent
    {
        public const string CURRENT_VERSION = "2.2.7";
        // private const string ENVIRONMENT = "development";
        public static List<string> DebugLogs = new List<string>();

        // Windows API to hide the console window completely
        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        const int SW_HIDE = 0;

        private const int HEALTH_PORT = 47831;
        private static TcpListener _healthListener;
        private static CancellationTokenSource _healthListenerCts;
        private static UpdateService _updateService;
        private static volatile bool _isDiagnosticBusy;

      private static string GetBaseUrl(string environments) => environments switch
{
    "production" => "https://weconfigprodserver.wehear.in",
    "development" => "https://weconfigdevserver.wehear.in",
    _ => "https://weconfigdevserver.wehear.in"
};

        [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr hWndNewOwner);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint uFormat);
        [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
        const uint CF_UNICODETEXT = 13;

        static async Task Main(string[] args)
        {
            // IMMEDIATELY HIDE WINDOW
            var handle = GetConsoleWindow();
            if (handle != IntPtr.Zero)
            {
                ShowWindow(handle, SW_HIDE);
            }

            KillOldInstances();

            string appDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WeHearAgent");
            string targetExePath = Path.Combine(appDataFolder, "WeHearDiagnostic.exe");
            string currentExePath = Process.GetCurrentProcess().MainModule.FileName;

            if (args.Any(a => string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine(CURRENT_VERSION);
                return;
            }

            bool isRunningFromAppData = currentExePath.Equals(targetExePath, StringComparison.OrdinalIgnoreCase);
            bool isBrowserTriggered = args.Any(a => a.Contains("session=", StringComparison.OrdinalIgnoreCase));

            if (!isRunningFromAppData)
            {
                HandleInstallationOrUpgrade(currentExePath, targetExePath, appDataFolder);

                // If this launch came from the browser protocol, continue the same
                // request using the installed copy so it can acknowledge startup.
                if (isBrowserTriggered && File.Exists(targetExePath))
                {
                    try
                    {
                        var startInfo = new ProcessStartInfo
                        {
                            FileName = targetExePath,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };

                        foreach (string arg in args)
                        {
                            startInfo.ArgumentList.Add(arg);
                        }

                        Process.Start(startInfo);
                    }
                    catch { }
                }

                return;
            }

            _updateService = new UpdateService(appDataFolder, targetExePath, CURRENT_VERSION);
            _updateService.CompletePendingUpdateOnStartup(args);

            if (args.Any(a => string.Equals(a, "--check-update", StringComparison.OrdinalIgnoreCase)))
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                bool restarted = await _updateService.CheckDownloadAndApplyIfReadyAsync(
                    () => false,
                    newVersion => UpdateService.LaunchUpdatedProcess(targetExePath, CURRENT_VERSION),
                    cts.Token);
                if (restarted)
                {
                    return;
                }
                return;
            }

            if (!isBrowserTriggered)
            {
                RegisterBrowserProtocol(currentExePath);
                using var backgroundCts = new CancellationTokenSource();
                // Keeps the agent available quietly when started without a protocol URL,
                // while periodically checking for and applying verified updates.
                await _updateService.RunBackgroundUpdateLoopAsync(
                    () => _isDiagnosticBusy,
                    newVersion =>
                    {
                        UpdateService.LaunchUpdatedProcess(targetExePath, CURRENT_VERSION);
                        backgroundCts.Cancel();
                    },
                    backgroundCts.Token);
                return;
            }

            var launchParams = ExtractQueryParams(args);
            string launchSessionId = launchParams.GetValueOrDefault("session", "");
            _isDiagnosticBusy = true;
            StartHealthServer(launchSessionId);

            try
            {
                await RunBrowserTriggeredFlow(args);
                // Keep the health endpoint available briefly after diagnostic work finishes,
                // so the browser has time to receive the one-second acknowledgement.
                await Task.Delay(TimeSpan.FromSeconds(5));
            }
            finally
            {
                _isDiagnosticBusy = false;
                StopHealthServer();
            }

            // Check and apply updates only after Bluetooth diagnostics and health acknowledgement finish.
            try
            {
                using var postRunUpdateCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                await _updateService.CheckDownloadAndApplyIfReadyAsync(
                    () => _isDiagnosticBusy,
                    newVersion => UpdateService.LaunchUpdatedProcess(targetExePath, CURRENT_VERSION),
                    postRunUpdateCts.Token);
            }
            catch { }
        }

        private static void HandleInstallationOrUpgrade(string sourceExe, string targetExe, string targetFolder)
        {
            string existingVersion = "None";

            try
            {
                Directory.CreateDirectory(targetFolder);
                try { foreach (string oldFile in Directory.GetFiles(targetFolder, "*.old")) File.Delete(oldFile); } catch { }
                try
                {
                    foreach (string activeExe in Directory.GetFiles(targetFolder, "*.exe"))
                    {
                        if (File.Exists(activeExe))
                        {
                            var fileInfo = FileVersionInfo.GetVersionInfo(activeExe);
                            existingVersion = fileInfo.ProductVersion ?? fileInfo.FileVersion ?? "2.1.0";
                            File.Move(activeExe, activeExe + $".{DateTime.Now.Ticks}.old");
                        }
                    }
                }
                catch { }

                File.Copy(sourceExe, targetExe, true);
                RegisterBrowserProtocol(targetExe);
            }
            catch (Exception)
            {
                RegisterBrowserProtocol(sourceExe);
            }
        }

      private static async Task RunBrowserTriggeredFlow(string[] args)
{
   
    var queryParams = ExtractQueryParams(args);

    string sessionId = queryParams.GetValueOrDefault("session", "");
    string patientId = queryParams.GetValueOrDefault("patientid", null);
    string patientUid = queryParams.GetValueOrDefault("patientuid", null);
    string minVersion = queryParams.GetValueOrDefault("minversion", null);
    string getEnvironment = queryParams.GetValueOrDefault("environment", "development");
    bool isMacId =
        queryParams.TryGetValue("ismacid", out var macIdValue)
        && bool.TryParse(macIdValue, out var parsedIsMacId)
        && parsedIsMacId;

string baseUrl = GetBaseUrl(getEnvironment).TrimEnd('/');

    var jsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    if (
        !string.IsNullOrEmpty(minVersion) &&
        CompareVersions(CURRENT_VERSION, minVersion) < 0
    )
    {
        var outdatedResult = new DiagnosticResult
        {
            SessionId = sessionId,
            AgentVersion = CURRENT_VERSION,
            Status = "outdated",
            DiplomaticMessage =
                $"Agent version v{CURRENT_VERSION} is outdated. " +
                $"Version v{minVersion} or newer is required."
        };

        string outdatedJson = JsonSerializer.Serialize(
            outdatedResult,
            jsonOptions
        );

        await PostJsonAsync(
            outdatedJson,
            $"{baseUrl}/api/diagnostic/submit"
        );

        await Task.Delay(1000);

        return;
    }

    var result = new DiagnosticResult
    {
        SessionId = sessionId,
        AgentVersion = CURRENT_VERSION,
        Status = "evaluated"
    };

    var aids = await ScanAllHearingAidsAsync();

    result.ConnectedHearingAids = aids;

    if (!isMacId)
    {
        result = RunFastBluetoothDiagnostic();

        result.SessionId = sessionId;
        result.AgentVersion = CURRENT_VERSION;
        result.Status = "evaluated";

        result.ConnectedHearingAids = aids;

        if (result.PrimaryAdapter != null)
        {
            result.PrimaryAdapter.ConnectedHearingAids = aids;
        }

        HydrateSystemDetails(result);
    }
    else
    {
        result.Category = 1;

        result.DiplomaticMessage =
            aids.Count > 0
                ? $"Found {aids.Count} connected hearing aid device(s)."
                : "No connected hearing aid devices found.";
    }

    if (!string.IsNullOrEmpty(sessionId))
    {
        string diagEndpoint =
            $"{baseUrl}/api/diagnostic/submit";

        string assignEndpoint =
            $"{baseUrl}/api/assign-device";

        string diagJson = JsonSerializer.Serialize(
            result,
            jsonOptions
        );

        bool diagSent = await PostJsonAsync(
            diagJson,
            diagEndpoint
        );

        if (isMacId && aids.Any())
        {
            var assignPayload = new
            {
                patientId = patientId,
                devices = aids
            };

            string assignJson = JsonSerializer.Serialize(
                assignPayload,
                jsonOptions
            );

            bool assignSent = await PostJsonAsync(
                assignJson,
                assignEndpoint
            );
        }
    }

    await Task.Delay(200);
}

        private static int CompareVersions(string v1, string v2)
        {
            try { return new Version(v1.Split('-')[0]).CompareTo(new Version(v2.Split('-')[0])); }
            catch { return string.Compare(v1, v2, StringComparison.OrdinalIgnoreCase); }
        }

        private static int ExtractChannelsFromName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return 0;
            if (name.Contains("32")) return 32;
            if (name.Contains("16")) return 16;
            if (name.Contains("8")) return 8;
            return 0;
        }

        private static async Task<List<HearingAidDevice>> ScanAllHearingAidsAsync()
        {
            var result = new List<HearingAidDevice>();
            var seenMacs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targetUuids = new[] { new Guid("0000fff0-0000-1000-8000-00805f9b34fb"), new Guid("0000fdc2-0000-1000-8000-00805f9b34fb") };

            try
            {
                var bleDevices = await DeviceInformation.FindAllAsync(BluetoothLEDevice.GetDeviceSelectorFromConnectionStatus(BluetoothConnectionStatus.Connected));
                foreach (var di in bleDevices)
                {
                    try
                    {
                        using var bleDevice = await BluetoothLEDevice.FromIdAsync(di.Id);
                        if (bleDevice == null) continue;
                        var gattServices = await bleDevice.GetGattServicesAsync(BluetoothCacheMode.Uncached);
                        if (gattServices.Status != Windows.Devices.Bluetooth.GenericAttributeProfile.GattCommunicationStatus.Success) continue;

                        bool isMatch = false; string detectedType = "Unknown";
                        foreach (var service in gattServices.Services)
                        {
                            if (service.Uuid == targetUuids[0]) { isMatch = true; detectedType = "RIC"; break; }
                            if (service.Uuid == targetUuids[1]) { isMatch = true; detectedType = "ITE"; break; }
                        }
                        string name = bleDevice.Name ?? "Unknown";
                        if (!isMatch && (name.Contains("RIC", StringComparison.OrdinalIgnoreCase) || name.Contains("ITE", StringComparison.OrdinalIgnoreCase) || name.Contains("WeHear", StringComparison.OrdinalIgnoreCase)))
                        {
                            isMatch = true; detectedType = name.Contains("RIC", StringComparison.OrdinalIgnoreCase) ? "RIC" : "ITE";
                        }
                        if (isMatch)
                        {
                            byte[] bytes = BitConverter.GetBytes(bleDevice.BluetoothAddress);
                            string mac = $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
                            if (!seenMacs.Contains(mac))
                            {
                                seenMacs.Add(mac);
                                string side = "Combined"; string lowerName = name.ToLowerInvariant();
                                if (Regex.IsMatch(lowerName, @"(_l|-l|\(l\)|\[l\]|\s+l$|\s+l\s+|left)")) side = "Left";
                                else if (Regex.IsMatch(lowerName, @"(_r|-r|\(r\)|\[r\]|\s+r$|\s+r\s+|right)")) side = "Right";
                                result.Add(new HearingAidDevice { Name = name, MacAddress = mac, Side = side, DeviceType = detectedType, ConnectionType = "BLE", Channels = ExtractChannelsFromName(name), IsConnected = true });
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            try
            {
                var classicDevices = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true));
                foreach (var di in classicDevices)
                {
                    try
                    {
                        using var classicDevice = await BluetoothDevice.FromIdAsync(di.Id);
                        if (classicDevice == null || classicDevice.ConnectionStatus != BluetoothConnectionStatus.Connected) continue;
                        string name = classicDevice.Name ?? "Unknown";
                        if (name.Contains("RIC", StringComparison.OrdinalIgnoreCase) || name.Contains("ITE", StringComparison.OrdinalIgnoreCase) || name.Contains("WeHear", StringComparison.OrdinalIgnoreCase))
                        {
                            byte[] bytes = BitConverter.GetBytes(classicDevice.BluetoothAddress);
                            string mac = $"{bytes[5]:X2}:{bytes[4]:X2}:{bytes[3]:X2}:{bytes[2]:X2}:{bytes[1]:X2}:{bytes[0]:X2}";
                            if (!seenMacs.Contains(mac))
                            {
                                seenMacs.Add(mac);
                                string side = "Combined"; string lowerName = name.ToLowerInvariant();
                                if (Regex.IsMatch(lowerName, @"(_l|-l|\(l\)|\[l\]|\s+l$|\s+l\s+|left)")) side = "Left";
                                else if (Regex.IsMatch(lowerName, @"(_r|-r|\(r\)|\[r\]|\s+r$|\s+r\s+|right)")) side = "Right";
                                result.Add(new HearingAidDevice { Name = name, MacAddress = mac, Side = side, DeviceType = name.Contains("RIC", StringComparison.OrdinalIgnoreCase) ? "RIC" : "ITE", ConnectionType = "Classic", Channels = ExtractChannelsFromName(name), IsConnected = true });
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }

            return result;
        }

        public static DiagnosticResult RunFastBluetoothDiagnostic()
        {
            var adapters = new List<BluetoothInfo>();
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, DeviceID, Manufacturer, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'");
                foreach (ManagementObject obj in searcher.Get().Cast<ManagementObject>())
                {
                    try
                    {
                        string pnpDeviceId = obj["DeviceID"]?.ToString() ?? "";
                        if (!pnpDeviceId.StartsWith("USB", StringComparison.OrdinalIgnoreCase) && !pnpDeviceId.StartsWith("PCI", StringComparison.OrdinalIgnoreCase)) continue;
                        var info = new BluetoothInfo { AdapterName = obj["Name"]?.ToString() ?? "Unknown", DeviceId = pnpDeviceId, DriverProvider = obj["Manufacturer"]?.ToString() ?? "Unknown", PnpStatusCode = obj["ConfigManagerErrorCode"] != null ? Convert.ToInt32(obj["ConfigManagerErrorCode"]) : 0 };
                        FetchDriverVersionFast(info); FetchBluetoothVersion(info, new List<string>()); adapters.Add(info);
                    }
                    catch { }
                }
            }
            catch { }

            if (adapters.Count == 0) return new DiagnosticResult { Category = 3, DiplomaticMessage = "No physical Bluetooth adapter detected." };
            var targetAdapter = adapters.FirstOrDefault(a => a.PnpStatusCode == 0) ?? adapters[0];
            if (targetAdapter.PnpStatusCode != 0) return new DiagnosticResult { Category = 3, PrimaryAdapter = targetAdapter, DiplomaticMessage = "Bluetooth hardware reporting system error." };
            if (targetAdapter.LmpVersion >= 0 && targetAdapter.LmpVersion < 6) return new DiagnosticResult { Category = 3, PrimaryAdapter = targetAdapter, DiplomaticMessage = $"Incompatible hardware detected ({targetAdapter.BluetoothVersion}). BLE required." };
            return new DiagnosticResult { Category = 1, PrimaryAdapter = targetAdapter, DiplomaticMessage = "Your system's Bluetooth meets all requirements." };
        }

        private static void HydrateSystemDetails(DiagnosticResult result)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string mfg = obj["Manufacturer"]?.ToString()?.Trim() ?? "";
                    string model = obj["Model"]?.ToString()?.Trim() ?? "";
                    result.SystemModel = $"{mfg} {model}".Trim();
                    break;
                }
            }
            catch { }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string cpu = obj["Name"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(cpu))
                    {
                        result.CpuModel = $"AGENT_v{CURRENT_VERSION} | {cpu}";
                        break;
                    }
                }
                if (string.IsNullOrEmpty(result.CpuModel)) result.CpuModel = $"AGENT_v{CURRENT_VERSION} | Unknown CPU";
            }
            catch { result.CpuModel = $"AGENT_v{CURRENT_VERSION} | Access Denied"; }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Caption, TotalVisibleMemorySize FROM Win32_OperatingSystem");
                foreach (ManagementObject obj in searcher.Get())
                {
                    string os = obj["Caption"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(os)) result.OsVersion = os;
                    if (ulong.TryParse(obj["TotalVisibleMemorySize"]?.ToString(), out ulong memKb)) result.TotalRam = $"{Math.Round(memKb / 1024.0 / 1024.0, 1)} GB";
                    break;
                }
            }
            catch { }
        }

        private static readonly Guid BluetoothRadioGuid = new Guid("A92F26CA-EDA7-4B1D-9DB2-27B68AA5A2EB");
        [StructLayout(LayoutKind.Sequential)] private struct DEVPROPKEY { public Guid fmtid; public uint pid; }
        [StructLayout(LayoutKind.Sequential)] private struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(IntPtr ClassGuid, string Enumerator, IntPtr hwndParent, uint Flags);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiEnumDeviceInfo", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiEnumDeviceInfo(IntPtr DeviceInfoSet, uint MemberIndex, ref SP_DEVINFO_DATA DeviceInfoData);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInstanceIdW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstanceId(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, StringBuilder DeviceInstanceId, uint DeviceInstanceIdSize, out uint RequiredSize);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDevicePropertyW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceProperty(IntPtr DeviceInfoSet, ref SP_DEVINFO_DATA DeviceInfoData, ref DEVPROPKEY PropertyKey, out uint PropertyType, byte[] PropertyBuffer, uint PropertyBufferSize, out uint RequiredSize, uint Flags);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

        private static void FetchBluetoothVersion(BluetoothInfo info, List<string> logs)
        {
            try
            {
                IntPtr devInfo = SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 0x00000004 | 0x00000002);
                if (devInfo == (IntPtr)(-1)) return;
                try
                {
                    var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    uint index = 0;
                    while (SetupDiEnumDeviceInfo(devInfo, index++, ref data))
                    {
                        var sb = new StringBuilder(512);
                        if (!SetupDiGetDeviceInstanceId(devInfo, ref data, sb, (uint)sb.Capacity, out _)) continue;
                        if (!string.Equals(sb.ToString(), info.DeviceId, StringComparison.OrdinalIgnoreCase)) continue;
                        var key = new DEVPROPKEY { fmtid = BluetoothRadioGuid, pid = 4 }; byte[] buf = new byte[256];
                        if (SetupDiGetDeviceProperty(devInfo, ref data, ref key, out _, buf, (uint)buf.Length, out _, 0))
                        {
                            uint raw = BitConverter.ToUInt32(buf, 0); info.LmpVersion = (int)raw;
                            info.BluetoothVersion = raw switch { 0 => "1.0b", 1 => "1.1", 2 => "1.2", 3 => "2.0 + EDR", 4 => "2.1 + EDR", 5 => "3.0 + HS", 6 => "4.0", 7 => "4.1", 8 => "4.2", 9 => "5.0", 10 => "5.1", 11 => "5.2", 12 => "5.3", 13 => "5.4", _ => raw > 0 ? $"LMP {raw}" : "Unknown" };
                        }
                        break;
                    }
                }
                finally { SetupDiDestroyDeviceInfoList(devInfo); }
            }
            catch { }
        }

        private static void StartHealthServer(string sessionId)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, HEALTH_PORT);
                listener.Start();

                _healthListener = listener;
                _healthListenerCts = new CancellationTokenSource();
                var token = _healthListenerCts.Token;

                _ = Task.Run(async () =>
                {
                    while (!token.IsCancellationRequested)
                    {
                        TcpClient client = null;
                        try
                        {
                            client = await listener.AcceptTcpClientAsync(token);
                            _ = Task.Run(async () =>
                            {
                                using (client)
                                using (var stream = client.GetStream())
                                using (var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true))
                                {
                                    string requestLine = await reader.ReadLineAsync();
                                    if (string.IsNullOrWhiteSpace(requestLine)) return;

                                    string[] requestParts = requestLine.Split(' ', 3);
                                    string method = requestParts.Length > 0 ? requestParts[0] : "";
                                    string target = requestParts.Length > 1 ? requestParts[1] : "/";

                                    // Consume headers before writing the response.
                                    string headerLine;
                                    while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync())) { }

                                    int statusCode = 200;
                                    string reason = "OK";
                                    object payload;

                                    if (method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                                    {
                                        payload = new { ok = true };
                                        statusCode = 204;
                                        reason = "No Content";
                                    }
                                    else if (!method.Equals("GET", StringComparison.OrdinalIgnoreCase))
                                    {
                                        payload = new { ok = false, error = "method_not_allowed" };
                                        statusCode = 405;
                                        reason = "Method Not Allowed";
                                    }
                                    else
                                    {
                                        Uri requestUri;
                                        try { requestUri = new Uri("http://127.0.0.1" + target); }
                                        catch
                                        {
                                            requestUri = new Uri("http://127.0.0.1/");
                                        }

                                        string requestedSession = ParseQueryString(requestUri.Query).GetValueOrDefault("sessionId", "");
                                        bool isHealthPath = requestUri.AbsolutePath.Equals("/health", StringComparison.OrdinalIgnoreCase);
                                        bool isUpdateStatusPath = requestUri.AbsolutePath.Equals("/update-status", StringComparison.OrdinalIgnoreCase);

                                        if (isUpdateStatusPath)
                                        {
                                            statusCode = 200;
                                            reason = "OK";
                                            payload = _updateService?.State ?? new UpdateState
                                            {
                                                CurrentVersion = CURRENT_VERSION,
                                                Status = UpdateStatus.Idle
                                            };
                                        }
                                        else
                                        {
                                            bool sessionMatches = isHealthPath
                                                && !string.IsNullOrWhiteSpace(sessionId)
                                                && string.Equals(requestedSession, sessionId, StringComparison.Ordinal);

                                            statusCode = sessionMatches ? 200 : (isHealthPath ? 409 : 404);
                                            reason = statusCode switch
                                            {
                                                200 => "OK",
                                                404 => "Not Found",
                                                409 => "Conflict",
                                                _ => "Error"
                                            };
                                            payload = new
                                            {
                                                ok = sessionMatches,
                                                running = true,
                                                agentVersion = CURRENT_VERSION,
                                                sessionId = sessionId,
                                                updateStatus = _updateService?.State?.Status.ToString() ?? "Idle",
                                                availableVersion = _updateService?.State?.AvailableVersion ?? "",
                                                downloadProgressPercent = _updateService?.State?.DownloadProgressPercent ?? 0
                                            };
                                        }
                                    }

                                    string json = JsonSerializer.Serialize(payload);
                                    byte[] body = statusCode == 204
                                        ? Array.Empty<byte>()
                                        : Encoding.UTF8.GetBytes(json);
                                    string headers = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                                        "Content-Type: application/json; charset=utf-8\r\n" +
                                        $"Content-Length: {body.Length}\r\n" +
                                        "Access-Control-Allow-Origin: *\r\n" +
                                        "Access-Control-Allow-Methods: GET, OPTIONS\r\n" +
                                        "Access-Control-Allow-Headers: Content-Type\r\n" +
                                        "Access-Control-Allow-Private-Network: true\r\n" +
                                        "Connection: close\r\n\r\n";
                                    byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                                    await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
                                    if (body.Length > 0 && statusCode != 204)
                                    {
                                        await stream.WriteAsync(body, 0, body.Length);
                                    }
                                    await stream.FlushAsync();
                                }
                            }, token);
                        }
                        catch (OperationCanceledException) { break; }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { if (token.IsCancellationRequested) break; }
                        catch { try { client?.Close(); } catch { } }
                    }
                }, token);
            }
            catch
            {
                // If the port is unavailable, React will receive no acknowledgement.
            }
        }

        private static void StopHealthServer()
        {
            try { _healthListenerCts?.Cancel(); } catch { }
            try { _healthListener?.Stop(); } catch { }
            _healthListener = null;
            _healthListenerCts?.Dispose();
            _healthListenerCts = null;
        }

        private static Dictionary<string, string> ParseQueryString(string query)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(query)) return values;

            foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int separatorIndex = part.IndexOf('=');
                if (separatorIndex < 0) continue;

                string key = Uri.UnescapeDataString(part.Substring(0, separatorIndex).Replace("+", " "));
                string value = Uri.UnescapeDataString(part.Substring(separatorIndex + 1).Replace("+", " "));
                values[key] = value;
            }

            return values;
        }

        private static Dictionary<string, string> ExtractQueryParams(string[] args)
        {
            var paramDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (args.Length == 0) return paramDict;
            string rawArg = args.FirstOrDefault(a => a.Contains("session=", StringComparison.OrdinalIgnoreCase)) ?? args[0];
            int questionMarkIdx = rawArg.IndexOf('?');
            if (questionMarkIdx == -1) return paramDict;
            foreach (string pair in rawArg.Substring(questionMarkIdx + 1).TrimEnd('/').Split('&'))
            {
                int separatorIndex = pair.IndexOf('=');
                if (separatorIndex <= 0) continue;

                string key = Uri.UnescapeDataString(pair.Substring(0, separatorIndex).Replace("+", " "));
                string value = Uri.UnescapeDataString(pair.Substring(separatorIndex + 1).Replace("+", " "));
                paramDict[key] = value;
            }
            return paramDict;
        }

        private static async Task<bool> PostJsonAsync(string jsonPayload, string endpoint)
        {
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");
                var response = await client.PostAsync(endpoint, content);
                return response.IsSuccessStatusCode;
            }
            catch { return false; }
        }

        private static void RegisterBrowserProtocol(string exePath)
        {
            try
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\wehear-bt"); } catch { }
                using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\wehear-bt");
                key.SetValue("", "URL:WeHear Diagnostic Protocol"); key.SetValue("URL Protocol", "");
                using var commandKey = key.CreateSubKey(@"shell\open\command");
                commandKey.SetValue("", $"\"{exePath}\" \"%1\"");
            }
            catch { }
        }

        private static void FetchDriverVersionFast(BluetoothInfo info)
        {
            try
            {
                using var enumKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Enum\{info.DeviceId}"); if (enumKey == null) return;
                var driverStr = enumKey.GetValue("Driver") as string; if (string.IsNullOrEmpty(driverStr)) return;
                using var classKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Class\{driverStr}"); if (classKey == null) return;
                info.DriverVersion = classKey.GetValue("DriverVersion") as string ?? "Unknown";
            }
            catch { }
        }

        private static void KillOldInstances()
        {
            try
            {
                int currentId = Process.GetCurrentProcess().Id;
                var processes = Process.GetProcesses().Where(p =>
    p.Id != currentId &&
    p.ProcessName.Equals("WeHearDiagnostic", StringComparison.OrdinalIgnoreCase));
                // var processes = Process.GetProcesses().Where(p => p.Id != currentId && (p.ProcessName.Equals("WeConfigBluetoothAgent", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("WeHearDiagnostic", StringComparison.OrdinalIgnoreCase)));
                foreach (var p in processes) { try { p.Kill(); p.WaitForExit(3000); } catch { } }
            }
            catch { }
        }
    }
}