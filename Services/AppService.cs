using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AdbExplorer.Helpers;
using AdbExplorer.Models;
using Microsoft.Win32;

namespace AdbExplorer.Services
{
    /// <summary>
    /// Provides app management for WSA (Windows Subsystem for Android) devices.
    /// The list of apps comes from Android over ADB when it can be reached; app names and icons
    /// come from what WSA keeps on Windows: its entries under the registry's Uninstall key, its
    /// Start menu shortcuts and its icon cache. Without ADB the list is made from those alone.
    /// </summary>
    public class AppService
    {
        private const string WsaPackageFamilyName =
            "MicrosoftCorporationII.WindowsSubsystemForAndroid_8wekyb3d8bbwe";

        private const string UninstallRegistryPath =
            @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

        // WSA's ADB address when Developer mode is on in WSA Settings
        private const string WsaAdbAddress = "127.0.0.1:58526";

        private static readonly string WsaLocalStatePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Packages", WsaPackageFamilyName, "LocalState");

        private static readonly string WsaClientPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft", "WindowsApps", WsaPackageFamilyName, "WsaClient.exe");

        private static readonly Regex PackageNameRegex =
            new(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+$", RegexOptions.Compiled);

        private static readonly Regex WsaLaunchArgumentsRegex =
            new(@"^\s*/launch\s+wsa://([A-Za-z0-9_.]+)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private AdbService? adbService;
        private string? deviceId;

        public AppService()
        {
        }

        /// <summary>
        /// An AppService that asks Android over ADB which apps are installed: deviceId when it is
        /// connected, otherwise a connected WSA device it finds itself.
        /// </summary>
        public AppService(AdbService? adbService, string? deviceId)
        {
            this.adbService = adbService;
            this.deviceId = deviceId;
        }

        private AdbService Adb => adbService ??= new AdbService();

        /// <summary>
        /// Why the last GetInstalledApps call could not ask Android, or null when it did.
        /// </summary>
        public string? LastDeviceProblem { get; private set; }

        /// <summary>
        /// Returns true if WSA is installed on this system.
        /// </summary>
        public static bool IsWsaInstalled()
        {
            return File.Exists(WsaClientPath) || Directory.Exists(WsaLocalStatePath);
        }

        /// <summary>
        /// Lists the installed apps that have a launcher icon, with display names and icons.
        /// Asks Android over ADB; when it cannot be reached, uses WSA's registry entries and
        /// Start menu shortcuts, which can miss apps or still list removed ones.
        /// </summary>
        public List<AppInfo> GetInstalledApps(bool includeSystemApps = false)
        {
            var registryApps = ReadRegistryApps();
            var shortcutApps = ReadStartMenuApps();
            var deviceApps = ReadDeviceApps(out string? deviceProblem);
            LastDeviceProblem = deviceProblem;

            IEnumerable<string> packages = deviceApps != null
                ? deviceApps.Launchable
                : registryApps.Keys.Union(shortcutApps.Keys, StringComparer.Ordinal);

            var apps = new List<AppInfo>();
            foreach (string packageName in packages)
            {
                bool isSystemApp = deviceApps?.UserInstalled != null
                    ? !deviceApps.UserInstalled.Contains(packageName) && !UserFacingGoogleApps.Contains(packageName)
                    : IsSystemPackage(packageName);

                if (!includeSystemApps && isSystemApp)
                    continue;

                registryApps.TryGetValue(packageName, out var registryApp);
                shortcutApps.TryGetValue(packageName, out var shortcutApp);

                apps.Add(new AppInfo
                {
                    PackageName = packageName,
                    Label = FirstNonEmpty(registryApp?.DisplayName, shortcutApp?.Label) ?? DeriveLabel(packageName),
                    IsSystemApp = isSystemApp,
                    Icon = LoadIcon(packageName, registryApp?.DisplayIcon, shortcutApp?.IconPath, shortcutApp?.IconIndex ?? 0)
                });
            }

            apps.Sort((a, b) => string.Compare(a.Label, b.Label, StringComparison.OrdinalIgnoreCase));
            return apps;
        }

        /// <summary>
        /// Launches a WSA app using WsaClient.exe.
        /// </summary>
        public void LaunchApp(string packageName)
        {
            if (File.Exists(WsaClientPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = WsaClientPath,
                    Arguments = $"/launch wsa://{packageName}",
                    UseShellExecute = false
                });
            }
            else
            {
                // Fallback: use the wsa:// protocol directly
                Process.Start(new ProcessStartInfo
                {
                    FileName = $"wsa://{packageName}",
                    UseShellExecute = true
                });
            }
        }

        /// <summary>
        /// Opens the WSA app settings screen for the given Android package.
        /// </summary>
        public void OpenAppSettings(string packageName)
        {
            if (TryOpenWsaAppSettings(packageName))
                return;

            OpenAppSettingsViaAdb(packageName);
        }

        /// <summary>
        /// Uninstalls a WSA app via ADB. Only after ADB reports a successful uninstall, removes
        /// its registry key and its WSA Start menu shortcut, so neither lists the app any longer.
        /// </summary>
        public bool UninstallApp(string packageName)
        {
            string id = ResolveDeviceId(out string? problem)
                ?? throw new InvalidOperationException(problem ?? "Android is not reachable over ADB.");

            var result = Adb.RunAdb($"-s {id} uninstall {packageName}", 30000);
            if (result.TimedOut)
                throw new TimeoutException("ADB timed out while uninstalling the app.");

            string details = FormatAdbProcessOutput(result.Output, result.Error);

            if (result.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(details)
                        ? $"adb uninstall exited with code {result.ExitCode}."
                        : $"adb uninstall failed:{Environment.NewLine}{details}");
            }

            if (!IsSuccessfulAdbUninstall(result.Output, result.Error))
            {
                throw new InvalidOperationException(
                    string.IsNullOrEmpty(details)
                        ? "adb uninstall did not report success."
                        : $"adb uninstall did not report success:{Environment.NewLine}{details}");
            }

            Registry.CurrentUser.DeleteSubKeyTree($@"{UninstallRegistryPath}\{packageName}", false);
            RemoveStartMenuShortcuts(packageName);
            return true;
        }

        /// <summary>
        /// Gets version info for a WSA app from the registry, or from Android when WSA has no
        /// registry entry for it.
        /// </summary>
        public string GetAppVersionInfo(string packageName)
        {
            using var appKey = Registry.CurrentUser.OpenSubKey(
                $@"{UninstallRegistryPath}\{packageName}");

            string info = $"Package: {packageName}";

            if (appKey != null)
            {
                string? version = appKey.GetValue("DisplayVersion") as string;
                string? publisher = appKey.GetValue("Publisher") as string;
                int? versionCode = appKey.GetValue("AndroidVersionCode") as int?;

                if (!string.IsNullOrEmpty(version))
                    info += $"\nVersion: {version}";
                if (versionCode.HasValue)
                    info += $" (code {versionCode.Value})";
                if (!string.IsNullOrEmpty(publisher))
                    info += $"\nPublisher: {publisher}";

                return info;
            }

            string? id = ResolveDeviceId(out _);
            if (id != null)
            {
                var result = Adb.RunAdb($"-s {id} shell dumpsys package {packageName}", 10000);
                var versionName = Regex.Match(result.Output, @"versionName=(\S+)");
                var versionCode = Regex.Match(result.Output, @"versionCode=(\d+)");

                if (versionName.Success)
                    info += $"\nVersion: {versionName.Groups[1].Value}" +
                            (versionCode.Success ? $" (code {versionCode.Groups[1].Value})" : "");
                else if (versionCode.Success)
                    info += $"\nVersion code: {versionCode.Groups[1].Value}";
            }

            return info;
        }

        /// <summary>
        /// Gets the path to the cached icon file (.ico) for a WSA app.
        /// </summary>
        public string? GetCachedIconPath(string packageName)
        {
            // Try .ico from WSA LocalState
            string icoPath = Path.Combine(WsaLocalStatePath, $"{packageName}.ico");
            if (File.Exists(icoPath)) return icoPath;

            string pngPath = Path.Combine(WsaLocalStatePath, $"{packageName}.png");
            if (File.Exists(pngPath)) return pngPath;

            return null;
        }

        // ─── Helpers ───────────────────────────────────────────────────────

        public static bool IsSuccessfulAdbUninstall(string output, string error)
        {
            return GetAdbProcessMessages(output, error)
                .Any(message => string.Equals(message, "Success", StringComparison.OrdinalIgnoreCase));
        }

        public static string GetWsaAppSettingsUri(string packageName)
        {
            return $"wsa-client://app-settings?package={Uri.EscapeDataString(packageName)}";
        }

        /// <summary>
        /// Package names from "cmd package query-activities" output: the lines that are just a
        /// component, "package/activity" (--components), possibly indented (--brief).
        /// </summary>
        public static HashSet<string> ParseLauncherPackages(string output)
        {
            var packages = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                int slash = line.IndexOf('/');
                if (slash <= 0 || line.Contains(' '))
                    continue;

                string packageName = line.Substring(0, slash);
                if (PackageNameRegex.IsMatch(packageName))
                    packages.Add(packageName);
            }

            return packages;
        }

        /// <summary>
        /// Packages from "pm list packages -f" whose APK lives under /data: apps the user installed,
        /// and system apps that were updated (Chrome, Gmail, YouTube, Play Store...). Apps that still
        /// run from the system image (Settings, Files...) are system apps.
        /// </summary>
        public static HashSet<string> ParseUserInstalledPackages(string output)
        {
            const string prefix = "package:";
            var packages = new HashSet<string>(StringComparer.Ordinal);
            foreach (string rawLine in output.Split('\n'))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                // package:<apk path>=<package>; the path itself can contain '='
                int separator = line.LastIndexOf('=');
                if (separator <= prefix.Length)
                    continue;

                string apkPath = line.Substring(prefix.Length, separator - prefix.Length);
                string packageName = line.Substring(separator + 1);
                if (apkPath.StartsWith("/data/", StringComparison.Ordinal) && PackageNameRegex.IsMatch(packageName))
                    packages.Add(packageName);
            }

            return packages;
        }

        /// <summary>
        /// The package a WSA shortcut launches, from its arguments ("/launch wsa://package"), or null.
        /// </summary>
        public static string? ParseWsaShortcutPackage(string arguments)
        {
            var match = WsaLaunchArgumentsRegex.Match(arguments);
            return match.Success ? match.Groups[1].Value : null;
        }

        private sealed record RegistryApp(string? DisplayName, string? DisplayIcon);

        private sealed record ShortcutApp(string Label, string IconPath, int IconIndex);

        private sealed record DeviceApps(HashSet<string> Launchable, HashSet<string>? UserInstalled);

        /// <summary>
        /// WSA's entries under HKCU's Uninstall key, by Android package name.
        /// </summary>
        private static Dictionary<string, RegistryApp> ReadRegistryApps()
        {
            var apps = new Dictionary<string, RegistryApp>(StringComparer.Ordinal);

            using var uninstallKey = Registry.CurrentUser.OpenSubKey(UninstallRegistryPath);
            if (uninstallKey == null) return apps;

            foreach (string subKeyName in uninstallKey.GetSubKeyNames())
            {
                using var appKey = uninstallKey.OpenSubKey(subKeyName);
                if (appKey == null) continue;

                string? androidPackage = appKey.GetValue("AndroidPackageName") as string;
                if (string.IsNullOrEmpty(androidPackage)) continue;

                apps[androidPackage] = new RegistryApp(
                    appKey.GetValue("DisplayName") as string,
                    appKey.GetValue("DisplayIcon") as string);
            }

            return apps;
        }

        /// <summary>
        /// WSA's Start menu shortcuts ("App name.lnk" running WsaClient.exe /launch wsa://package),
        /// by package name. They name the apps that have no registry entry.
        /// </summary>
        private static Dictionary<string, ShortcutApp> ReadStartMenuApps()
        {
            var apps = new Dictionary<string, ShortcutApp>(StringComparer.Ordinal);
            foreach (var (path, packageName, shortcut) in EnumerateWsaShortcuts())
            {
                apps.TryAdd(packageName, new ShortcutApp(
                    Path.GetFileNameWithoutExtension(path), shortcut.IconPath, shortcut.IconIndex));
            }

            return apps;
        }

        private static IEnumerable<(string Path, string PackageName, ShortcutInfo Shortcut)> EnumerateWsaShortcuts()
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrEmpty(programs) || !Directory.Exists(programs))
                yield break;

            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            foreach (string path in Directory.EnumerateFiles(programs, "*.lnk", options))
            {
                var shortcut = ShortcutHelper.TryReadShortcut(path);
                if (shortcut == null) continue;

                string? packageName = ParseWsaShortcutPackage(shortcut.Arguments);
                if (packageName == null) continue;

                yield return (path, packageName, shortcut);
            }
        }

        private static void RemoveStartMenuShortcuts(string packageName)
        {
            foreach (var (path, shortcutPackage, _) in EnumerateWsaShortcuts().ToList())
            {
                if (!string.Equals(shortcutPackage, packageName, StringComparison.Ordinal))
                    continue;

                try
                {
                    File.Delete(path);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Could not delete the shortcut {path}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Asks Android which apps have a launcher icon, and which packages were installed or updated
        /// by the user. Returns null, with the reason in problem, when Android cannot be asked.
        /// </summary>
        private DeviceApps? ReadDeviceApps(out string? problem)
        {
            string? id = ResolveDeviceId(out problem);
            if (id == null)
                return null;

            var launchable = new HashSet<string>(StringComparer.Ordinal);
            foreach (string listing in new[] { "--components", "--brief" })
            {
                var result = Adb.RunAdb(
                    $"-s {id} shell cmd package query-activities {listing} " +
                    "-a android.intent.action.MAIN -c android.intent.category.LAUNCHER", 15000);
                launchable.UnionWith(ParseLauncherPackages(result.Output));
                if (launchable.Count > 0)
                    break;
            }

            if (launchable.Count == 0)
            {
                problem = "Android did not list its apps";
                return null;
            }

            var paths = Adb.RunAdb($"-s {id} shell pm list packages -f", 15000);
            var userInstalled = ParseUserInstalledPackages(paths.Output);

            return new DeviceApps(launchable, userInstalled.Count > 0 ? userInstalled : null);
        }

        /// <summary>
        /// The ADB device to ask: the one given to the constructor when it is connected, otherwise a
        /// connected WSA device. When none is connected but WSA is running, connects to WSA's ADB
        /// address once. Returns null, with the reason in problem, when there is no such device.
        /// </summary>
        private string? ResolveDeviceId(out string? problem)
        {
            problem = null;
            try
            {
                var online = Adb.GetDevices()
                    .Where(d => d.Status == "device")
                    .Select(d => d.Id)
                    .ToList();

                if (deviceId != null && online.Contains(deviceId))
                    return deviceId;

                string? wsaDevice = online.FirstOrDefault(IsWsaDevice);
                bool wsaRunning = IsWsaRunning();

                if (wsaDevice == null && wsaRunning && !online.Contains(WsaAdbAddress))
                {
                    Adb.RunAdb($"connect {WsaAdbAddress}", 5000);
                    bool connected = Adb.GetDevices().Any(d => d.Id == WsaAdbAddress && d.Status == "device");
                    if (connected && IsWsaDevice(WsaAdbAddress))
                        wsaDevice = WsaAdbAddress;
                }

                if (wsaDevice != null)
                {
                    deviceId = wsaDevice;
                    return wsaDevice;
                }

                problem = wsaRunning
                    ? "Android is not reachable over ADB (Developer mode off in WSA Settings?)"
                    : "Android is not running";
                return null;
            }
            catch (Exception ex)
            {
                problem = $"ADB is not available ({ex.Message})";
                return null;
            }
        }

        private bool IsWsaDevice(string id)
        {
            var result = Adb.RunAdb($"-s {id} shell getprop ro.hardware", 5000);
            return result.Output.Trim().StartsWith("windows", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsWsaRunning()
        {
            var processes = Process.GetProcessesByName("vmmemWSA");
            foreach (var process in processes)
                process.Dispose();

            return processes.Length > 0;
        }

        private bool TryOpenWsaAppSettings(string packageName)
        {
            string uri = GetWsaAppSettingsUri(packageName);

            try
            {
                if (File.Exists(WsaClientPath))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = WsaClientPath,
                        Arguments = $"/deeplink {uri}",
                        UseShellExecute = false
                    });
                }
                else
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = uri,
                        UseShellExecute = true
                    });
                }

                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to open WSA app settings deep link: {ex.Message}");
                return false;
            }
        }

        private void OpenAppSettingsViaAdb(string packageName)
        {
            string id = ResolveDeviceId(out string? problem)
                ?? throw new InvalidOperationException(problem ?? "Android is not reachable over ADB.");

            var result = Adb.RunAdb(
                $"-s {id} shell am start -a android.settings.APPLICATION_DETAILS_SETTINGS -d package:{packageName}",
                10000);

            if (result.TimedOut)
                throw new TimeoutException("ADB timed out while opening app settings.");

            if (result.ExitCode != 0)
            {
                string details = FormatAdbProcessOutput(result.Output, result.Error);

                if (string.IsNullOrEmpty(details))
                    details = $"adb exited with code {result.ExitCode}.";

                throw new InvalidOperationException(details);
            }
        }

        private static string FormatAdbProcessOutput(string output, string error)
        {
            return string.Join(Environment.NewLine, GetAdbProcessMessages(output, error));
        }

        private static IEnumerable<string> GetAdbProcessMessages(string output, string error)
        {
            return new[] { error, output }
                .SelectMany(text => text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                .Select(message => message.Trim())
                .Where(message => !string.IsNullOrEmpty(message));
        }

        private static string? FirstNonEmpty(params string?[] values)
        {
            return values.FirstOrDefault(value => !string.IsNullOrEmpty(value));
        }

        private ImageSource? LoadIcon(string packageName, string? displayIcon, string? shortcutIconPath, int shortcutIconIndex)
        {
            // The registry's DisplayIcon first, then WSA's icon cache, then the Start menu shortcut's icon
            // (WSA-Next's shortcuts for system apps take theirs from WSA-Next.exe)
            var candidates = new (string? Path, int Index)[]
            {
                SplitIconLocation(displayIcon),
                (Path.Combine(WsaLocalStatePath, $"{packageName}.png"), 0),
                (Path.Combine(WsaLocalStatePath, $"{packageName}.ico"), 0),
                (shortcutIconPath, shortcutIconIndex)
            };

            foreach (var (candidate, index) in candidates)
            {
                if (string.IsNullOrEmpty(candidate))
                    continue;

                string path = Environment.ExpandEnvironmentVariables(candidate);
                if (!File.Exists(path))
                    continue;

                string extension = Path.GetExtension(path);
                var icon = extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                           extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)
                    ? TryExtractIcon(path, index)
                    : TryLoadImageFile(path);
                if (icon != null) return icon;
            }

            return null;
        }

        /// <summary>
        /// Splits an icon location such as "C:\path\app.exe,1" into the file and the icon index.
        /// </summary>
        private static (string? Path, int Index) SplitIconLocation(string? location)
        {
            if (string.IsNullOrWhiteSpace(location))
                return (null, 0);

            int comma = location.LastIndexOf(',');
            if (comma > 0 && int.TryParse(location.AsSpan(comma + 1), out int index))
                return (location.Substring(0, comma).Trim().Trim('"'), index);

            return (location.Trim().Trim('"'), 0);
        }

        private static ImageSource? TryExtractIcon(string path, int index)
        {
            try
            {
                using var icon = System.Drawing.Icon.ExtractIcon(path, index, 48);
                if (icon == null)
                    return null;

                var bitmap = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                    icon.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        private static ImageSource? TryLoadImageFile(string path)
        {
            try
            {
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.UriSource = new Uri(path);
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 48;
                bitmap.EndInit();
                bitmap.Freeze();
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        public static string DeriveLabel(string packageName)
        {
            var parts = packageName.Split('.');
            string last = parts.Length > 0 ? parts[^1] : packageName;

            last = last.Replace('_', ' ').Replace('-', ' ');
            if (last.Length > 0)
            {
                last = System.Text.RegularExpressions.Regex.Replace(
                    last, @"(?<=[a-z])(?=[A-Z])", " ");
                last = string.Join(' ', last.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(w => char.ToUpper(w[0]) + w.Substring(1)));
            }

            return last;
        }

        // Google apps that should appear even when "Show system apps" is off
        private static readonly HashSet<string> UserFacingGoogleApps = new(StringComparer.Ordinal)
        {
            "com.android.chrome",
            "com.google.android.apps.docs",       // Google Drive
            "com.google.android.gm",              // Gmail
            "com.android.vending",                 // Play Store
        };

        private static bool IsSystemPackage(string packageName)
        {
            if (UserFacingGoogleApps.Contains(packageName))
                return false;

            return packageName.StartsWith("com.android.", StringComparison.Ordinal) ||
                   packageName.StartsWith("com.google.android.", StringComparison.Ordinal) ||
                   packageName.StartsWith("android", StringComparison.Ordinal);
        }
    }
}
