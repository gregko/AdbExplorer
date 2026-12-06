using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AdbExplorer.Models;

namespace AdbExplorer.Services
{
    /// <summary>
    /// How the current device gives root access.
    /// </summary>
    public enum RootMethod
    {
        /// <summary>No root access.</summary>
        None,

        /// <summary>Commands are wrapped in "su -c" (Magisk, KernelSU, SuperSU).</summary>
        Su,

        /// <summary>
        /// adbd itself runs as root ("adb root"), as on userdebug and eng builds such as
        /// WSA-Next and emulator images. Commands run as root without su.
        /// </summary>
        AdbRoot
    }

    /// <summary>
    /// Exit code and output of one adb run. ExitCode is -1 when the run timed out.
    /// </summary>
    public sealed record AdbResult(int ExitCode, string Output, string Error, bool TimedOut)
    {
        public string AllText => string.IsNullOrEmpty(Error) ? Output : Output + Error;
    }

    public class AdbService
    {
        private string adbPath = "adb";
        private string? currentDeviceId;
        private bool isRootMode = false;
        private RootMethod rootMethod = RootMethod.None;
        private bool adbdIsRoot = false;
        private readonly HashSet<string> pushMoveWorkaroundDevices = new HashSet<string>(StringComparer.Ordinal);
        private CancellationTokenSource? deviceTrackerCts;
        private Task? deviceTrackerTask;
        private Process? deviceTrackerProcess;

        public bool IsRootMode
        {
            get => isRootMode;
            set => isRootMode = value;
        }

        /// <summary>
        /// How the current device gives root access, as found by <see cref="DetectRootMethod"/>.
        /// </summary>
        public RootMethod CurrentRootMethod => rootMethod;

        /// <summary>
        /// True when adbd on the current device runs as root, so every command already runs as root.
        /// </summary>
        public bool IsAdbdRoot => adbdIsRoot;

        public AdbService()
        {
            // Try to find adb in PATH or common locations
            if (!IsAdbAvailable())
            {
                var commonPaths = new[]
                {
                    @"C:\Program Files (x86)\Android\android-sdk\platform-tools\adb.exe",
                    @"C:\Android\platform-tools\adb.exe",
                    @"C:\adb\adb.exe",
                    @"C:\Users\" + Environment.UserName + @"\AppData\Local\Android\Sdk\platform-tools\adb.exe"
                };

                foreach (var path in commonPaths)
                {
                    if (System.IO.File.Exists(path))
                    {
                        adbPath = path;
                        break;
                    }
                }
            }
        }

        private bool IsAdbAvailable()
        {
            try
            {
                ExecuteCommand("version");
                return true;
            }
            catch
            {
                return false;
            }
        }

        public event EventHandler? DevicesChanged;

        public void StartDeviceTracking()
        {
            if (deviceTrackerTask != null && !deviceTrackerTask.IsCompleted)
                return;

            deviceTrackerCts?.Cancel();
            deviceTrackerCts = new CancellationTokenSource();
            Trace.WriteLine("ADB device tracker starting.");
            deviceTrackerTask = Task.Run(() => TrackDevicesLoopAsync(deviceTrackerCts.Token));
        }

        public void StopDeviceTracking()
        {
            deviceTrackerCts?.Cancel();
            deviceTrackerCts = null;

            if (deviceTrackerProcess != null)
            {
                try
                {
                    if (!deviceTrackerProcess.HasExited)
                    {
                        deviceTrackerProcess.Kill();
                    }
                }
                catch
                {
                    // Ignore cleanup failures
                }
                finally
                {
                    deviceTrackerProcess.Dispose();
                    deviceTrackerProcess = null;
                }
            }

            Trace.WriteLine("ADB device tracker stopped.");
            deviceTrackerTask = null;
        }

        private async Task TrackDevicesLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                Process? process = null;
                try
                {
                    process = new Process
                    {
                        StartInfo = new ProcessStartInfo
                        {
                            FileName = adbPath,
                            Arguments = "track-devices",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            StandardOutputEncoding = Encoding.UTF8
                        }
                    };

                    process.ErrorDataReceived += (s, args) =>
                    {
                        if (!string.IsNullOrEmpty(args.Data))
                        {
                            Trace.WriteLine($"ADB track-devices stderr: {args.Data}");
                        }
                    };

                    deviceTrackerProcess = process;
                    process.Start();
                    process.BeginErrorReadLine();

                    using var reader = process.StandardOutput;

                    Trace.WriteLine("ADB device tracker triggered initial refresh.");
                    RaiseDevicesChanged();

                    while (!reader.EndOfStream && !token.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null)
                        {
                            break;
                        }

                        Trace.WriteLine($"ADB track-devices output: '{line}'");

                        // Skip "List of devices" header if present
                        if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        // Skip blank lines
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        // Check if line starts with 4-character hex length prefix (e.g., "0017", "0030")
                        // This indicates the start of a new device snapshot from adb track-devices
                        if (line.Length >= 4 &&
                            IsHexDigit(line[0]) && IsHexDigit(line[1]) &&
                            IsHexDigit(line[2]) && IsHexDigit(line[3]))
                        {
                            Trace.WriteLine("ADB device tracker detected new snapshot (length prefix).");
                            RaiseDevicesChanged();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"ADB device tracker error: {ex.Message}");
                }
                finally
                {
                    if (process != null)
                    {
                        try
                        {
                            if (!process.HasExited)
                            {
                                process.Kill();
                            }
                        }
                        catch
                        {
                        }
                        process.Dispose();
                    }

                    if (ReferenceEquals(deviceTrackerProcess, process))
                    {
                        deviceTrackerProcess = null;
                    }
                }

                if (!token.IsCancellationRequested)
                {
                    Trace.WriteLine("ADB device tracker scheduling retry after exit.");
                    RaiseDevicesChanged();
                    try
                    {
                        await Task.Delay(1000, token).ConfigureAwait(false);
                    }
                    catch (TaskCanceledException)
                    {
                        break;
                    }
                }
            }

            Trace.WriteLine("ADB device tracker loop exited.");
        }

        private void RaiseDevicesChanged()
        {
            Trace.WriteLine("ADB device tracker noticed change.");
            var handlers = DevicesChanged;
            if (handlers == null)
                return;

            foreach (EventHandler handler in handlers.GetInvocationList())
            {
                try
                {
                    handler.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"ADB device change handler error: {ex.Message}");
                }
            }
        }

        private static bool IsHexDigit(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
        }

        public void SetCurrentDevice(string deviceId)
        {
            if (!string.Equals(currentDeviceId, deviceId, StringComparison.Ordinal))
            {
                // Root access belongs to a device: forget it until DetectRootMethod runs for the new one.
                isRootMode = false;
                rootMethod = RootMethod.None;
                adbdIsRoot = false;
            }

            currentDeviceId = deviceId;
        }

        public List<AndroidDevice> GetDevices()
        {
            var devices = new List<AndroidDevice>();
            var output = ExecuteCommand("devices -l");

            var lines = output.Split('\n').Skip(1); // Skip header
            foreach (var line in lines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;

                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var device = new AndroidDevice
                    {
                        Id = parts[0],
                        Status = parts[1]
                    };

                    // Extract model if available
                    var modelMatch = Regex.Match(line, @"model:(\S+)");
                    if (modelMatch.Success)
                    {
                        device.Model = modelMatch.Groups[1].Value;
                    }
                    else
                    {
                        device.Model = device.Id;
                    }

                    devices.Add(device);
                }
            }

            return devices;
        }

        public string ExecuteShellCommand(string command)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            // With adb root, adbd itself runs as root, so the plain shell already is a root shell.
            if (isRootMode && rootMethod != RootMethod.AdbRoot)
            {
                return ExecuteCommand($"-s {currentDeviceId} shell su -c '{EscapeForSingleQuote(command)}'");
            }

            return ExecuteCommand($"-s {currentDeviceId} shell {command}");
        }

        /// <summary>
        /// Execute a shell command explicitly as root, regardless of the IsRootMode setting.
        /// Used for root-aware push/pull staging operations.
        /// </summary>
        public string ExecuteRootShellCommand(string command)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            if (rootMethod == RootMethod.AdbRoot)
            {
                return ExecuteCommand($"-s {currentDeviceId} shell {command}");
            }

            return ExecuteCommand($"-s {currentDeviceId} shell su -c '{EscapeForSingleQuote(command)}'");
        }

        /// <summary>
        /// Escape a string for use inside single quotes in a shell command.
        /// Single quotes don't allow any escapes, so we end the quote, add an escaped single quote,
        /// and start a new quoted section: ' -> '\''
        /// </summary>
        private string EscapeForSingleQuote(string s)
        {
            return s.Replace("'", "'\\''");
        }

        /// <summary>
        /// Escape a path for use in adb shell commands.
        /// Uses backslash escaping for shell special characters.
        /// Double quotes can't be used because Windows argv parsing strips them
        /// before ADB receives the arguments.
        /// </summary>
        public string EscapePathForShell(string path)
        {
            var sb = new System.Text.StringBuilder(path.Length * 2);
            foreach (char c in path)
            {
                if (" \t\"'$`\\!#&|;(){}[]<>?*~^".IndexOf(c) >= 0)
                {
                    sb.Append('\\');
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        public string ExecuteCommand(string arguments)
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };

            process.Start();
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (!string.IsNullOrEmpty(error) && !error.Contains("Warning"))
            {
                // Don't throw for certain expected messages
                if (!error.Contains("adb: warning:") && !error.Contains("not found"))
                {
                    System.Diagnostics.Debug.WriteLine($"ADB Error: {error}");
                }
            }

            return output;
        }

        /// <summary>
        /// Runs adb and returns its exit code with both output streams. Unlike ExecuteCommand it
        /// gives up after timeoutMs, so a device that does not answer cannot hang the caller.
        /// </summary>
        public AdbResult RunAdb(string arguments, int timeoutMs)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };

            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(timeoutMs))
            {
                // Kill only this adb client: its process tree can include the adb server it started.
                try { process.Kill(); } catch { }
                return new AdbResult(-1, string.Empty, string.Empty, true);
            }

            process.WaitForExit(); // let the output readers finish
            return new AdbResult(process.ExitCode, outputTask.GetAwaiter().GetResult(),
                errorTask.GetAwaiter().GetResult(), false);
        }

        public bool PullFile(string remotePath, string localPath)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            try
            {
                // Ensure the local directory exists
                string? localDir = System.IO.Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(localDir) && !System.IO.Directory.Exists(localDir))
                {
                    System.IO.Directory.CreateDirectory(localDir);
                }

                var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = adbPath,
                        Arguments = $"-s {currentDeviceId} pull \"{remotePath}\" \"{localPath}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };

                process.Start();
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();

                // Check if pull was successful
                if (process.ExitCode == 0 && System.IO.File.Exists(localPath))
                {
                    System.Diagnostics.Debug.WriteLine($"Successfully pulled {remotePath} to {localPath}");
                    return true;
                }
                else
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to pull {remotePath}: Exit code {process.ExitCode}, Error: {error}");

                    // If there's an error, throw it so we can handle it properly
                    if (!string.IsNullOrEmpty(error) && !error.Contains("Warning"))
                    {
                        throw new Exception($"ADB pull failed: {error}");
                    }

                    return false;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Exception pulling file {remotePath}: {ex.Message}");
                throw;
            }
        }

        public void PushFile(string localPath, string remotePath)
        {
            PushFile(localPath, remotePath, true);
        }

        public void PushFile(string localPath, string remotePath, bool setPermissions)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            if (!System.IO.File.Exists(localPath) && !System.IO.Directory.Exists(localPath))
                throw new System.IO.FileNotFoundException($"Local file not found: {localPath}");

            if (RequiresPushMoveWorkaround())
            {
                if (!TryPushViaTempMove(localPath, remotePath, setPermissions, null, CancellationToken.None, 0, out string? workaroundError))
                {
                    throw new Exception($"ADB push failed (workaround): {workaroundError ?? "Unknown error"}");
                }
                return;
            }

            var result = RunAdbPush(localPath, remotePath);
            bool hasFchownError = IsFchownPermissionError(result.Error);
            if (hasFchownError)
            {
                MarkPushMoveWorkaround();
                if (!TryPushViaTempMove(localPath, remotePath, setPermissions, null, CancellationToken.None, 0, out string? workaroundError))
                {
                    throw new Exception($"ADB push failed (workaround): {workaroundError ?? "Unknown error"}");
                }
                return;
            }

            bool isRealError = IsPushError(result.ExitCode, result.Error, allowFchownWarning: true);
            if (isRealError)
            {
                throw new Exception($"ADB push failed: {result.Error}");
            }

            // Set permissions to 660 (-rw-rw----) after pushing the file
            if (setPermissions)
            {
                try
                {
                    ExecuteShellCommand($"chmod 660 {EscapePathForShell(remotePath)}");
                }
                catch
                {
                    // Ignore permission errors, some paths may not allow chmod
                }
            }
        }

        public void SetFilePermissions(string remotePath, string permissions = "660")
        {
            try
            {
                ExecuteShellCommand($"chmod {permissions} {EscapePathForShell(remotePath)}");
            }
            catch
            {
                // Ignore permission errors
            }
        }

        // Enhanced file transfer methods with progress tracking
        public bool PullFileWithProgress(string remotePath, string localPath, IProgress<long> progress, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            try
            {
                // Ensure the local directory exists
                string? localDir = System.IO.Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(localDir) && !System.IO.Directory.Exists(localDir))
                {
                    System.IO.Directory.CreateDirectory(localDir);
                }

                var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = adbPath,
                        Arguments = $"-s {currentDeviceId} pull \"{remotePath}\" \"{localPath}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8
                    }
                };

                process.Start();

                // Start a task to monitor file size for progress
                Task progressTask = Task.Run(async () =>
                {
                    var fileInfo = new System.IO.FileInfo(localPath);
                    while (!process.HasExited && !cancellationToken.IsCancellationRequested)
                    {
                        if (fileInfo.Exists)
                        {
                            fileInfo.Refresh();
                            progress?.Report(fileInfo.Length);
                        }
                        await Task.Delay(100, cancellationToken);
                    }
                });

                // Read output and error streams
                string output = process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();

                if (cancellationToken.IsCancellationRequested)
                {
                    try { process.Kill(); } catch { }
                    return false;
                }

                process.WaitForExit();
                progressTask.Wait(1000); // Wait for progress task to complete

                // Report final size if successful
                if (process.ExitCode == 0 && System.IO.File.Exists(localPath))
                {
                    var finalInfo = new System.IO.FileInfo(localPath);
                    progress?.Report(finalInfo.Length);
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Exception pulling file with progress {remotePath}: {ex.Message}");
                throw;
            }
        }

        public bool PushFileWithProgress(string localPath, string remotePath, IProgress<long> progress, CancellationToken cancellationToken)
        {
            return PushFileWithProgress(localPath, remotePath, progress, cancellationToken, true);
        }

        public bool PushFileWithProgress(string localPath, string remotePath, IProgress<long> progress, CancellationToken cancellationToken, bool setPermissions)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            if (!System.IO.File.Exists(localPath) && !System.IO.Directory.Exists(localPath))
                throw new System.IO.FileNotFoundException($"Local file not found: {localPath}");

            try
            {
                // Get source file size
                long totalSize = 0;
                if (System.IO.File.Exists(localPath))
                {
                    var fileInfo = new System.IO.FileInfo(localPath);
                    totalSize = fileInfo.Length;
                }
                else if (System.IO.Directory.Exists(localPath))
                {
                    totalSize = GetDirectorySize(new System.IO.DirectoryInfo(localPath));
                }

                if (RequiresPushMoveWorkaround())
                {
                    if (!TryPushViaTempMove(localPath, remotePath, setPermissions, progress, cancellationToken, totalSize, out string? workaroundError))
                    {
                        System.Diagnostics.Debug.WriteLine($"ADB push workaround failed: {workaroundError}");
                        return false;
                    }

                    progress?.Report(totalSize);
                    return true;
                }

                var result = RunAdbPushWithProgress(localPath, remotePath, progress, cancellationToken, totalSize);
                if (result.Canceled)
                {
                    return false;
                }

                bool hasFchownError = IsFchownPermissionError(result.Error);
                if (hasFchownError)
                {
                    MarkPushMoveWorkaround();
                    progress?.Report(0);
                    if (!TryPushViaTempMove(localPath, remotePath, setPermissions, progress, cancellationToken, totalSize, out string? workaroundError))
                    {
                        System.Diagnostics.Debug.WriteLine($"ADB push workaround failed: {workaroundError}");
                        return false;
                    }

                    progress?.Report(totalSize);
                    return true;
                }

                bool isRealError = IsPushError(result.ExitCode, result.Error, allowFchownWarning: true);
                if (isRealError)
                {
                    return false;
                }

                // Report completion
                progress?.Report(totalSize);

                // Set permissions after pushing the file
                if (setPermissions)
                {
                    try
                    {
                        ExecuteShellCommand($"chmod 660 {EscapePathForShell(remotePath)}");
                    }
                    catch { }
                }

                return true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Exception pushing file with progress {localPath}: {ex.Message}");
                throw;
            }
        }

        private bool RequiresPushMoveWorkaround()
        {
            return !string.IsNullOrEmpty(currentDeviceId) && pushMoveWorkaroundDevices.Contains(currentDeviceId);
        }

        private void MarkPushMoveWorkaround()
        {
            if (!string.IsNullOrEmpty(currentDeviceId))
            {
                pushMoveWorkaroundDevices.Add(currentDeviceId);
            }
        }

        private static bool IsFchownPermissionError(string error)
        {
            if (string.IsNullOrWhiteSpace(error))
                return false;

            return error.Contains("remote fchown failed", StringComparison.OrdinalIgnoreCase) ||
                   error.Contains("fchown failed: Operation not permitted", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPushError(int exitCode, string error, bool allowFchownWarning)
        {
            if (exitCode == 0)
                return false;

            if (string.IsNullOrEmpty(error))
                return false;

            if (error.Contains("Warning", StringComparison.OrdinalIgnoreCase))
                return false;

            if (error.Contains("1 file pushed", StringComparison.OrdinalIgnoreCase))
                return false;

            if (allowFchownWarning && error.Contains("fchown failed", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        private static bool HasShellCommandError(string output)
        {
            if (string.IsNullOrWhiteSpace(output))
                return false;

            return output.Contains("No such", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("cannot", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("permission denied", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("not permitted", StringComparison.OrdinalIgnoreCase) ||
                   output.Contains("error", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryPushViaTempMove(string localPath, string remotePath, bool setPermissions, IProgress<long>? progress, CancellationToken cancellationToken, long totalSize, out string? errorMessage)
        {
            errorMessage = null;
            string tempPath = GetTempRemotePath();
            bool localIsDirectory = System.IO.Directory.Exists(localPath);
            string destinationPath = ResolveDestinationPath(localPath, remotePath);

            if (progress == null)
            {
                var result = RunAdbPush(localPath, tempPath);
                if (IsPushError(result.ExitCode, result.Error, allowFchownWarning: false))
                {
                    errorMessage = result.Error;
                    return false;
                }
            }
            else
            {
                var result = RunAdbPushWithProgress(localPath, tempPath, progress, cancellationToken, totalSize);
                if (result.Canceled)
                {
                    errorMessage = "Canceled";
                    return false;
                }

                if (IsPushError(result.ExitCode, result.Error, allowFchownWarning: false))
                {
                    errorMessage = result.Error;
                    return false;
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                errorMessage = "Canceled";
                return false;
            }

            if (localIsDirectory && IsRemoteDirectory(destinationPath))
            {
                string copyResult = ExecuteShellCommand($"cp -r {EscapePathForShell(tempPath + "/.")} {EscapePathForShell(destinationPath + "/")} 2>&1");
                if (HasShellCommandError(copyResult))
                {
                    errorMessage = copyResult;
                    TryDeleteRemotePath(tempPath);
                    return false;
                }

                TryDeleteRemotePath(tempPath);
            }
            else
            {
                string moveResult = ExecuteShellCommand($"mv -f {EscapePathForShell(tempPath)} {EscapePathForShell(destinationPath)} 2>&1");
                if (HasShellCommandError(moveResult))
                {
                    errorMessage = moveResult;
                    TryDeleteRemotePath(tempPath);
                    return false;
                }
            }

            if (setPermissions)
            {
                try
                {
                    ExecuteShellCommand($"chmod 660 {EscapePathForShell(destinationPath)}");
                }
                catch
                {
                }
            }

            return true;
        }

        private void TryDeleteRemotePath(string remotePath)
        {
            try
            {
                ExecuteShellCommand($"rm -rf {EscapePathForShell(remotePath)}");
            }
            catch
            {
            }
        }

        private string GetTempRemotePath()
        {
            return $"/data/local/tmp/AdbExplorer_{Guid.NewGuid():N}";
        }

        private string ResolveDestinationPath(string localPath, string remotePath)
        {
            bool remoteIsDirectory = IsRemoteDirectory(remotePath) || remotePath.EndsWith("/", StringComparison.Ordinal);
            if (!remoteIsDirectory)
                return remotePath;

            string baseName = GetLocalBaseName(localPath);
            if (remotePath.EndsWith("/", StringComparison.Ordinal))
                return remotePath + baseName;

            return remotePath + "/" + baseName;
        }

        private string GetLocalBaseName(string localPath)
        {
            string trimmed = System.IO.Path.TrimEndingDirectorySeparator(localPath);
            string name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrEmpty(name) ? "payload" : name;
        }

        private bool IsRemoteDirectory(string remotePath)
        {
            try
            {
                string result = ExecuteShellCommand($"test -d {EscapePathForShell(remotePath)} && echo dir");
                return result.Trim().Equals("dir", StringComparison.Ordinal);
            }
            catch
            {
                return false;
            }
        }

        private (int ExitCode, string Error) RunAdbPush(string localPath, string remotePath)
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = $"-s {currentDeviceId} push \"{localPath}\" \"{remotePath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };

            process.Start();
            _ = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            return (process.ExitCode, error);
        }

        private (int ExitCode, string Error, bool Canceled) RunAdbPushWithProgress(string localPath, string remotePath, IProgress<long>? progress, CancellationToken cancellationToken, long totalSize)
        {
            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = adbPath,
                    Arguments = $"-s {currentDeviceId} push \"{localPath}\" \"{remotePath}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8
                }
            };

            process.Start();

            Task progressTask = Task.Run(async () =>
            {
                string line;
                var reader = process.StandardOutput;
                while ((line = await reader.ReadLineAsync()) != null && !cancellationToken.IsCancellationRequested)
                {
                    // ADB push output format: "[percentage]% [transferred]/[total]"
                    // Example: "[ 45%] /data/local/tmp/file.txt"
                    if (line.Contains("%"))
                    {
                        var match = Regex.Match(line, @"\[\s*(\d+)%\]");
                        if (match.Success && int.TryParse(match.Groups[1].Value, out int percentage))
                        {
                            long bytesTransferred = (totalSize * percentage) / 100;
                            progress?.Report(bytesTransferred);
                        }
                    }
                }
            });

            string error = process.StandardError.ReadToEnd();

            if (cancellationToken.IsCancellationRequested)
            {
                try { process.Kill(); } catch { }
                int exitCode = process.HasExited ? process.ExitCode : -1;
                return (exitCode, error, true);
            }

            process.WaitForExit();
            progressTask.Wait(1000);

            return (process.ExitCode, error, false);
        }

        private long GetDirectorySize(System.IO.DirectoryInfo directory)
        {
            try
            {
                long size = 0;
                var files = directory.GetFiles("*", System.IO.SearchOption.AllDirectories);
                foreach (var file in files)
                {
                    size += file.Length;
                }
                return size;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Finds out, without changing anything on the device, how the current device gives root access:
        /// adbd already running as root, su (Magisk, KernelSU), or adbd able to restart as root on a
        /// debuggable build (ro.debuggable=1) where su does not work, such as WSA-Next, which has no su, and
        /// emulator images, whose su does not take "su -c". A working su comes first: it needs no restart
        /// of adbd, which would drop a USB connection for a moment.
        /// </summary>
        public RootMethod DetectRootMethod(int suTimeoutMs = 10000)
        {
            rootMethod = RootMethod.None;
            adbdIsRoot = false;

            if (string.IsNullOrEmpty(currentDeviceId))
                return rootMethod;

            var probe = RunAdb($"-s {currentDeviceId} shell \"id -u; getprop ro.debuggable\"", 10000);
            var (uid, debuggable) = ParseRootProbe(probe.Output);

            if (uid == "0")
            {
                rootMethod = RootMethod.AdbRoot;
                adbdIsRoot = true;
            }
            else if (CanUseSu(suTimeoutMs))
            {
                rootMethod = RootMethod.Su;
            }
            else if (debuggable)
            {
                rootMethod = RootMethod.AdbRoot;
            }

            return rootMethod;
        }

        /// <summary>
        /// Turns root mode on or off for the current device. With su this only changes how commands are
        /// run; with adb root it restarts adbd as root (or back as the shell user) and waits until the
        /// device answers again. IsRootMode reflects the outcome. Returns null on success, or why it failed.
        /// </summary>
        public string? SetRootMode(bool enable)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                return "No device selected.";

            if (rootMethod != RootMethod.AdbRoot)
            {
                if (enable && rootMethod == RootMethod.None)
                {
                    isRootMode = false;
                    return "This device does not give root access.";
                }

                isRootMode = enable;
                return null;
            }

            string? error = RestartAdbd(enable);
            if (error != null && enable && CanUseSu(10000))
            {
                // adb root was refused (for example "Rooted debugging" is off), but su works.
                rootMethod = RootMethod.Su;
                isRootMode = true;
                return null;
            }

            isRootMode = adbdIsRoot;
            return error;
        }

        /// <summary>
        /// Restarts adbd as root or as the shell user ("adb root" / "adb unroot") and waits until the
        /// device answers as that user. Returns null on success, or why it failed.
        /// </summary>
        private string? RestartAdbd(bool asRoot)
        {
            string verb = asRoot ? "root" : "unroot";
            var result = RunAdb($"-s {currentDeviceId} {verb}", 15000);
            if (result.TimedOut)
                return $"adb {verb} did not answer.";

            string message = result.AllText.Trim();
            if (!IsAdbdRestartAccepted(message, asRoot))
                return string.IsNullOrEmpty(message) ? $"adb {verb} failed." : message;

            string? uid = WaitForAdbdUser(asRoot, 20000);
            if (uid == null)
                return $"The device did not answer again after adb {verb}.";

            adbdIsRoot = uid == "0";
            if (adbdIsRoot != asRoot)
                return asRoot ? "adbd did not restart as root." : "adbd keeps running as root on this device.";

            return null;
        }

        /// <summary>
        /// Polls the current device until its shell answers as root (asRoot) or as another user.
        /// Returns the last uid seen, or null when the device did not answer at all.
        /// </summary>
        private string? WaitForAdbdUser(bool asRoot, int timeoutMs)
        {
            var stopwatch = Stopwatch.StartNew();
            string? lastUid = null;

            while (stopwatch.ElapsedMilliseconds < timeoutMs)
            {
                var result = RunAdb($"-s {currentDeviceId} shell id -u", 5000);
                string uid = result.Output.Trim();

                if (result.ExitCode == 0 && IsNumeric(uid))
                {
                    lastUid = uid;
                    if ((uid == "0") == asRoot)
                        return uid;
                }
                else if (IsNetworkSerial(currentDeviceId))
                {
                    // A device connected with "adb connect" may need connecting again after adbd restarts.
                    RunAdb($"connect {currentDeviceId}", 5000);
                }

                Thread.Sleep(300);
            }

            return lastUid;
        }

        /// <summary>
        /// Checks whether su gives root on the current device: runs "su -c id" and looks for uid=0.
        /// Gives up after timeoutMs, which also covers su apps that wait for a confirmation.
        /// </summary>
        private bool CanUseSu(int timeoutMs)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                return false;

            try
            {
                return RunAdb($"-s {currentDeviceId} shell su -c id", timeoutMs).Output.Contains("uid=0");
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Parses the output of "id -u; getprop ro.debuggable": the uid of adbd's shell and whether
        /// the build is debuggable (so that "adb root" can work).
        /// </summary>
        public static (string Uid, bool Debuggable) ParseRootProbe(string output)
        {
            var lines = output.Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .ToArray();

            string uid = lines.Length > 0 && IsNumeric(lines[0]) ? lines[0] : "";
            bool debuggable = lines.Length > 1 && lines[1] == "1";
            return (uid, debuggable);
        }

        /// <summary>
        /// True when "adb root" / "adb unroot" accepted the request: adbd restarts, or already runs that
        /// way. Refusals read like "adbd cannot run as root in production builds".
        /// </summary>
        public static bool IsAdbdRestartAccepted(string message, bool asRoot)
        {
            return message.Contains("restarting adbd", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains(asRoot ? "already running as root" : "not running as root",
                       StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNumeric(string s)
        {
            return s.Length > 0 && s.All(char.IsAsciiDigit);
        }

        private static bool IsNetworkSerial(string? deviceId)
        {
            return !string.IsNullOrEmpty(deviceId) && Regex.IsMatch(deviceId, @"^[^\s:]+:\d+$");
        }

        /// <summary>
        /// Pull a file from a restricted path using root access.
        /// Copies the file to /data/local/tmp via su, then does a normal adb pull.
        /// </summary>
        public bool PullFileAsRoot(string remotePath, string localPath)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            string tempPath = GetTempRemotePath();

            try
            {
                // Copy from restricted location to temp using su
                ExecuteRootShellCommand($"cp {EscapePathForShell(remotePath)} {EscapePathForShell(tempPath)}");
                ExecuteRootShellCommand($"chmod 644 {EscapePathForShell(tempPath)}");

                // Normal pull from temp
                bool success = PullFile(tempPath, localPath);
                return success;
            }
            finally
            {
                // Clean up temp file
                try { ExecuteRootShellCommand($"rm -f {EscapePathForShell(tempPath)}"); } catch { }
            }
        }

        /// <summary>
        /// Push a file to a restricted path using root access.
        /// Pushes to /data/local/tmp, then moves to destination via su.
        /// </summary>
        public void PushFileAsRoot(string localPath, string remotePath, bool setPermissions)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            if (!System.IO.File.Exists(localPath) && !System.IO.Directory.Exists(localPath))
                throw new System.IO.FileNotFoundException($"Local file not found: {localPath}");

            string tempPath = GetTempRemotePath();

            // Push to temp (normal adb push, no root needed for /data/local/tmp)
            var result = RunAdbPush(localPath, tempPath);
            if (IsPushError(result.ExitCode, result.Error, allowFchownWarning: false))
            {
                throw new Exception($"ADB push failed: {result.Error}");
            }

            // Move from temp to destination using su
            string moveResult = ExecuteRootShellCommand($"mv -f {EscapePathForShell(tempPath)} {EscapePathForShell(remotePath)}");
            if (HasShellCommandError(moveResult))
            {
                TryDeleteRemotePath(tempPath);
                throw new Exception($"Root move failed: {moveResult}");
            }

            if (setPermissions)
            {
                try { ExecuteRootShellCommand($"chmod 660 {EscapePathForShell(remotePath)}"); } catch { }
            }
        }

        /// <summary>
        /// Pull a file from a restricted path using root access, with progress tracking.
        /// </summary>
        public bool PullFileAsRootWithProgress(string remotePath, string localPath, IProgress<long> progress, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            string tempPath = GetTempRemotePath();

            try
            {
                // Copy from restricted location to temp using su
                ExecuteRootShellCommand($"cp {EscapePathForShell(remotePath)} {EscapePathForShell(tempPath)}");
                ExecuteRootShellCommand($"chmod 644 {EscapePathForShell(tempPath)}");

                // Pull from temp with progress
                bool success = PullFileWithProgress(tempPath, localPath, progress, cancellationToken);
                return success;
            }
            finally
            {
                // Clean up temp file
                try { ExecuteRootShellCommand($"rm -f {EscapePathForShell(tempPath)}"); } catch { }
            }
        }

        /// <summary>
        /// Push a file to a restricted path using root access, with progress tracking.
        /// </summary>
        public bool PushFileAsRootWithProgress(string localPath, string remotePath, IProgress<long> progress, CancellationToken cancellationToken, bool setPermissions)
        {
            if (string.IsNullOrEmpty(currentDeviceId))
                throw new InvalidOperationException("No device selected");

            if (!System.IO.File.Exists(localPath) && !System.IO.Directory.Exists(localPath))
                throw new System.IO.FileNotFoundException($"Local file not found: {localPath}");

            long totalSize = 0;
            if (System.IO.File.Exists(localPath))
            {
                totalSize = new System.IO.FileInfo(localPath).Length;
            }
            else if (System.IO.Directory.Exists(localPath))
            {
                totalSize = GetDirectorySize(new System.IO.DirectoryInfo(localPath));
            }

            string tempPath = GetTempRemotePath();

            // Push to temp with progress
            var result = RunAdbPushWithProgress(localPath, tempPath, progress, cancellationToken, totalSize);
            if (result.Canceled)
                return false;

            if (IsPushError(result.ExitCode, result.Error, allowFchownWarning: false))
            {
                TryDeleteRemotePath(tempPath);
                return false;
            }

            // Move from temp to destination using su
            string moveResult = ExecuteRootShellCommand($"mv -f {EscapePathForShell(tempPath)} {EscapePathForShell(remotePath)}");
            if (HasShellCommandError(moveResult))
            {
                TryDeleteRemotePath(tempPath);
                return false;
            }

            progress?.Report(totalSize);

            if (setPermissions)
            {
                try { ExecuteRootShellCommand($"chmod 660 {EscapePathForShell(remotePath)}"); } catch { }
            }

            return true;
        }
    }
}
