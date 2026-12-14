using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using SMBLibrary;
using SMBLibrary.Authentication.GSSAPI;
using SMBLibrary.Authentication.NTLM;
using SMBLibrary.Server;
using SMBLibrary.Win32;

namespace OpenSMB.Service.Engine;

[SupportedOSPlatform("windows")]
public sealed class OpenSmbServerEngine : IDisposable
{
    private readonly ConfigStore _configStore;
    private readonly Port445Manager _port445Manager;
    private readonly ILogger<OpenSmbServerEngine> _logger;
    private readonly TransferStats _transferStats = new();
    private readonly BruteForceTracker _bruteForceTracker = new();
    private readonly SessionAccessTracker _sessionAccessTracker = new();
    private readonly ConcurrentDictionary<string, string?> _userUniqueSessionKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();

    private SMBServer? _server;
    private SMBShareCollection? _activeShares;
    private IPEndPoint? _lastAcceptedEndPoint;
    private readonly Dictionary<string, string> _mountedSharePaths = new(StringComparer.OrdinalIgnoreCase);
    private AppConfig _currentConfig;
    private bool _isRunning;
    private DateTimeOffset? _startedAtUtc;
    private string _lastError = string.Empty;

    private long _lastSampleTimestamp = Stopwatch.GetTimestamp();
    private long _lastSampleReadBytes;
    private long _lastSampleWrittenBytes;
    private double _lastReadBytesPerSec;
    private double _lastWriteBytesPerSec;

    public OpenSmbServerEngine(
        ConfigStore configStore,
        Port445Manager port445Manager,
        ILogger<OpenSmbServerEngine> logger)
    {
        _configStore = configStore;
        _port445Manager = port445Manager;
        _logger = logger;
        _currentConfig = _configStore.LoadOrCreateDefault();
        _transferStats.UpdateLimits(_currentConfig.Server.MaxReadMbPerSec, _currentConfig.Server.MaxWriteMbPerSec);
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _isRunning;
            }
        }
    }

    public AppConfig GetConfig()
    {
        lock (_sync)
        {
            _currentConfig = _configStore.LoadOrCreateDefault();
            return _currentConfig;
        }
    }

    public (bool Success, string Message) Start()
    {
        lock (_sync)
        {
            if (_isRunning)
            {
                return (true, "OpenSMB is already running.");
            }

            _currentConfig = _configStore.LoadOrCreateDefault();
            var settings = _currentConfig.Server;
            _transferStats.UpdateLimits(settings.MaxReadMbPerSec, settings.MaxWriteMbPerSec);

            if (!_currentConfig.Users.Any(u => u.CanAuthenticate))
            {
                _lastError = "Initial setup required: create or import at least one enabled user account before starting.";
                _logger.LogWarning("{Message}", _lastError);
                return (false, _lastError);
            }

            if (!settings.EnableSmb1 && !settings.EnableSmb2 && !settings.EnableSmb3)
            {
                _lastError = "At least one SMB dialect (SMB2 or SMB3) must be enabled.";
                return (false, _lastError);
            }

            if (settings.AutoFreePort445)
            {
                var portState = _port445Manager.InspectPort445(ConfigStore.FixedSmbPort);
                if (portState.IsPortBusy && portState.OwningPid != Environment.ProcessId)
                {
                    var freeResult = _port445Manager.FreePort445(ConfigStore.FixedSmbPort);
                    if (!freeResult.Success)
                    {
                        _lastError = freeResult.Message;
                        _logger.LogWarning("{Message}", freeResult.Message);
                        return (false, freeResult.Message);
                    }
                }
            }

            try
            {
                var authProvider = new HybridNtlmMechanism(GetUserPassword, LookupUserAuth);
                var auditingAuth = new AuditingNtlmMechanism(authProvider, HandleNtlmAuthResult);
                var gssProvider = new GSSProvider(auditingAuth);

                _activeShares = BuildShares(_currentConfig.Shares);
                var bindIp = IPAddress.TryParse(settings.BindAddress, out var parsedIp)
                    ? parsedIp
                    : IPAddress.Any;

                _server = new SMBServer(_activeShares, gssProvider);
                _server.ConnectionRequested += (_, args) =>
                {
                    var snapshot = _currentConfig.Server;
                    if (snapshot.EnableAutoBan && _bruteForceTracker.IsBanned(args.IPEndPoint.Address, out var ban))
                    {
                        args.Accept = false;
                        _logger.LogWarning(
                            "[SECURITY] Rejected SMB connection from auto-banned IP {RemoteEndPoint} (expires {ExpiresAtUtc:HH:mm:ss} UTC)",
                            args.IPEndPoint,
                            ban!.ExpiresAtUtc);
                        return;
                    }

                    bool allowed = IpFilterEvaluator.IsAllowed(
                        args.IPEndPoint.Address,
                        snapshot.EnableIpFilter,
                        snapshot.AllowedIpRules,
                        snapshot.BlockedIpRules);
                    args.Accept = allowed;

                    if (!allowed)
                    {
                        _logger.LogWarning("[SECURITY] Blocked SMB connection from {RemoteEndPoint} (IP Access Control)", args.IPEndPoint);
                    }
                    else
                    {
                        _lastAcceptedEndPoint = args.IPEndPoint;
                        _logger.LogInformation("Incoming SMB connection from {RemoteEndPoint}", args.IPEndPoint);
                    }
                };
                _server.LogEntryAdded += (_, entry) =>
                {
                    var sev = entry.Severity.ToString();
                    if (sev is "Error" or "Critical" or "Warning")
                    {
                        _logger.LogWarning("[SMB:{Severity}] {Source}: {Message}", sev, entry.Source, entry.Message);
                    }
                    else if (entry.Source.Contains("Auth", StringComparison.OrdinalIgnoreCase) ||
                             entry.Message.Contains("Logon", StringComparison.OrdinalIgnoreCase) ||
                             entry.Message.Contains("Failed", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("[SMB:{Severity}] {Source}: {Message}", sev, entry.Source, entry.Message);
                    }
                };

                TimeSpan? idleTimeout = settings.IdleTimeoutMinutes > 0
                    ? TimeSpan.FromMinutes(settings.IdleTimeoutMinutes)
                    : null;

                _server.Start(
                    bindIp,
                    SMBTransportType.DirectTCPTransport,
                    settings.EnableSmb1,
                    settings.EnableSmb2,
                    settings.EnableSmb3,
                    idleTimeout
                );

                _isRunning = true;
                _startedAtUtc = DateTimeOffset.UtcNow;
                _lastError = string.Empty;

                _port445Manager.EnsureFirewallRule(ConfigStore.FixedSmbPort);

                var msg = $"OpenSMB started on {bindIp}:{ConfigStore.FixedSmbPort} with {_activeShares.Count} share(s).";
                _logger.LogInformation("{Message}", msg);
                return (true, msg);
            }
            catch (Exception ex)
            {
                _isRunning = false;
                _server = null;
                _activeShares = null;
                _mountedSharePaths.Clear();
                _lastError = ex.Message;
                _logger.LogError(ex, "Failed to start OpenSMB server on port {Port}", ConfigStore.FixedSmbPort);
                return (false, $"Start failed: {ex.Message}");
            }
        }
    }

    public (bool Success, string Message) Stop()
    {
        lock (_sync)
        {
            if (!_isRunning || _server is null)
            {
                return (true, "OpenSMB is already stopped.");
            }

            try
            {
                _server.Stop();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while stopping SMBServer.");
            }
            finally
            {
                _server = null;
                _activeShares = null;
                _mountedSharePaths.Clear();
                _sessionAccessTracker.Clear();
                _userUniqueSessionKeys.Clear();
                _isRunning = false;
                _startedAtUtc = null;
                _lastReadBytesPerSec = 0;
                _lastWriteBytesPerSec = 0;
            }

            _logger.LogInformation("OpenSMB server stopped.");
            return (true, "OpenSMB stopped.");
        }
    }

    public (bool Success, string Message) SaveConfigAndReload(AppConfig updatedConfig)
    {
        lock (_sync)
        {
            var previousServer = _currentConfig.Server;
            var saved = _configStore.Save(updatedConfig);
            _currentConfig = saved;
            _transferStats.UpdateLimits(saved.Server.MaxReadMbPerSec, saved.Server.MaxWriteMbPerSec);

            if (!_isRunning || _server is null || _activeShares is null)
            {
                return (true, "Configuration saved.");
            }

            if (!saved.Users.Any(u => u.CanAuthenticate))
            {
                Stop();
                _lastError = "Server stopped because no enabled user accounts remain.";
                return (true, "Configuration saved. Server stopped because no enabled users remain.");
            }

            bool listenerSettingsChanged =
                !string.Equals(previousServer.BindAddress, saved.Server.BindAddress, StringComparison.OrdinalIgnoreCase) ||
                previousServer.EnableSmb1 != saved.Server.EnableSmb1 ||
                previousServer.EnableSmb2 != saved.Server.EnableSmb2 ||
                previousServer.EnableSmb3 != saved.Server.EnableSmb3 ||
                previousServer.IdleTimeoutMinutes != saved.Server.IdleTimeoutMinutes;

            if (listenerSettingsChanged)
            {
                _logger.LogInformation("Network, dialect, or idle timeout settings changed; restarting SMB listener.");
                Stop();
                return Start();
            }

            // Hot-apply Users, Shares & IP Filter Rules without interrupting active TCP connections!
            SyncSharesLive(saved.Shares);
            _lastError = string.Empty;
            _logger.LogInformation("Configuration saved and applied live without restarting SMB server.");
            return (true, "Saved and applied live (no restart needed).");
        }
    }

    public (bool Success, string Message, string BackupJson) ExportEncryptedBackup(string passphrase)
    {
        lock (_sync)
        {
            try
            {
                var current = _configStore.LoadOrCreateDefault();
                var json = ConfigBackupService.ExportToJson(current, passphrase);
                _logger.LogInformation("Exported encrypted configuration backup.");
                return (true, "Encrypted backup created.", json);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, string.Empty);
            }
        }
    }

    public (bool Success, string Message) ImportEncryptedBackup(string backupJson, string passphrase)
    {
        try
        {
            var restored = ConfigBackupService.ImportFromJson(backupJson, passphrase);
            var result = SaveConfigAndReload(restored);
            if (result.Success)
            {
                _logger.LogInformation("Restored configuration from encrypted backup.");
            }
            return result;
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public (bool Success, string Message) DisconnectClient(string clientEndPoint)
    {
        lock (_sync)
        {
            if (!_isRunning || _server is null)
            {
                return (false, "Server is not running.");
            }

            if (!IPEndPoint.TryParse(clientEndPoint.Trim(), out var ep))
            {
                return (false, $"Invalid client endpoint: {clientEndPoint}");
            }

            try
            {
                _server.TerminateConnection(ep);
                _logger.LogInformation("Disconnected client {ClientEndPoint} by administrator request.", ep);
                return (true, $"Disconnected {ep}.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to disconnect client {ClientEndPoint}", ep);
                return (false, $"Disconnect failed: {ex.Message}");
            }
        }
    }

    public ServerStatusDto GetStatus()
    {
        lock (_sync)
        {
            UpdateTransferRatesLocked();

            var settings = _currentConfig.Server;
            var status = new ServerStatusDto
            {
                IsRunning = _isRunning,
                NeedsInitialSetup = _currentConfig.Users.Count == 0,
                Port = ConfigStore.FixedSmbPort,
                BindAddress = settings.BindAddress,
                MachineName = Environment.MachineName,
                LastError = _lastError,
                StartedAtUtc = _startedAtUtc,
                Port445 = _port445Manager.InspectPort445(ConfigStore.FixedSmbPort),
                ShareCount = _currentConfig.Shares.Count(s => s.IsEnabled),
                UserCount = _currentConfig.Users.Count(u => u.IsEnabled),
                TotalBytesRead = _transferStats.TotalBytesRead,
                TotalBytesWritten = _transferStats.TotalBytesWritten,
                ReadBytesPerSec = _isRunning ? _lastReadBytesPerSec : 0,
                WriteBytesPerSec = _isRunning ? _lastWriteBytesPerSec : 0,
                AutoBannedIps = settings.EnableAutoBan ? _bruteForceTracker.GetActiveBans() : new List<AutoBannedIpDto>()
            };

            if (_isRunning && _server is not null)
            {
                try
                {
                    var sessions = _server.GetSessionsInformation();
                    var activeKeys = new HashSet<string>(StringComparer.Ordinal);
                    var userSessionGroups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

                    foreach (var s in sessions)
                    {
                        var endPoint = s.ClientEndPoint?.ToString() ?? "Unknown";
                        var createdUtc = s.CreationDT.ToUniversalTime();
                        var sessionKey = MakeSessionKey(endPoint, createdUtc);
                        activeKeys.Add(sessionKey);

                        var userName = string.IsNullOrEmpty(s.UserName) ? "(Anonymous)" : s.UserName;
                        if (!string.IsNullOrEmpty(s.UserName))
                        {
                            if (!userSessionGroups.TryGetValue(s.UserName, out var list))
                            {
                                list = new List<string>();
                                userSessionGroups[s.UserName] = list;
                            }
                            list.Add(sessionKey);
                        }

                        var openFiles = ExtractOpenFiles(s, out var liveHandles);
                        var recentFiles = _sessionAccessTracker.ReconcileAndSnapshot(sessionKey, liveHandles);

                        status.ActiveSessions.Add(new ActiveSessionDto
                        {
                            ClientEndPoint = endPoint,
                            MachineName = s.MachineName ?? string.Empty,
                            Username = userName,
                            Dialect = s.Dialect.ToString(),
                            CreationTimeUtc = createdUtc,
                            OpenFileCount = openFiles.Count,
                            OpenFiles = openFiles,
                            RecentFiles = recentFiles
                        });
                    }

                    _sessionAccessTracker.PruneDisconnectedSessions(activeKeys);

                    _userUniqueSessionKeys.Clear();
                    foreach (var kv in userSessionGroups)
                    {
                        _userUniqueSessionKeys[kv.Key] = kv.Value.Count == 1 ? kv.Value[0] : null;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not enumerate active SMB sessions.");
                }
            }

            return status;
        }
    }

    private void UpdateTransferRatesLocked()
    {
        long nowTicks = Stopwatch.GetTimestamp();
        double elapsedSec = (double)(nowTicks - _lastSampleTimestamp) / Stopwatch.Frequency;
        if (elapsedSec < 0.4)
        {
            return;
        }

        long currentRead = _transferStats.TotalBytesRead;
        long currentWritten = _transferStats.TotalBytesWritten;

        _lastReadBytesPerSec = Math.Max(0, (currentRead - _lastSampleReadBytes) / elapsedSec);
        _lastWriteBytesPerSec = Math.Max(0, (currentWritten - _lastSampleWrittenBytes) / elapsedSec);

        _lastSampleReadBytes = currentRead;
        _lastSampleWrittenBytes = currentWritten;
        _lastSampleTimestamp = nowTicks;
    }

    private static string MakeSessionKey(string clientEndPoint, DateTime creationTimeUtc) =>
        $"{clientEndPoint}|{creationTimeUtc.Ticks}";

    private void OnShareFileAccessed(string displayPath, string accessLabel, string userName)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(displayPath))
        {
            return;
        }

        if (_userUniqueSessionKeys.TryGetValue(userName, out var sessionKey) && !string.IsNullOrEmpty(sessionKey))
        {
            _sessionAccessTracker.RecordImmediateAccess(sessionKey, displayPath, accessLabel);
        }
    }

    private static List<string> ExtractOpenFiles(
        SessionInformation session,
        out List<(string Path, string Access, DateTimeOffset OpenedUtc)> liveHandles)
    {
        var results = new List<string>();
        liveHandles = new List<(string Path, string Access, DateTimeOffset OpenedUtc)>();
        try
        {
            if (session.OpenFiles is IEnumerable enumerable)
            {
                var nowUtc = DateTime.UtcNow;
                foreach (var item in enumerable)
                {
                    if (item is OpenFileInformation openFile)
                    {
                        var share = (openFile.ShareName ?? string.Empty).Trim();
                        var relPath = (openFile.Path ?? string.Empty).TrimStart('\\', '/');
                        var displayPath = string.IsNullOrEmpty(share)
                            ? (string.IsNullOrEmpty(relPath) ? "(Root)" : relPath)
                            : (string.IsNullOrEmpty(relPath) ? $"\\{share}" : $"\\{share}\\{relPath}");

                        var accessLabel = openFile.FileAccess switch
                        {
                            FileAccess.ReadWrite => "Read/Write",
                            FileAccess.Write => "Write",
                            _ => "Read"
                        };

                        var openedUtc = openFile.OpenedDT.ToUniversalTime();
                        var openedDuration = nowUtc - openedUtc;
                        var durationLabel = FormatDuration(openedDuration);
                        results.Add($"{displayPath} [{accessLabel}, {durationLabel}]");
                        liveHandles.Add((displayPath, accessLabel, new DateTimeOffset(openedUtc, TimeSpan.Zero)));
                    }
                    else if (item is not null)
                    {
                        var itemType = item.GetType();
                        var shareName = (itemType.GetProperty("ShareName")?.GetValue(item) ?? itemType.GetField("ShareName")?.GetValue(item))?.ToString() ?? string.Empty;
                        var path = (itemType.GetProperty("Path")?.GetValue(item) ?? itemType.GetField("Path")?.GetValue(item))?.ToString() ?? item.ToString() ?? string.Empty;
                        var display = string.IsNullOrEmpty(shareName) ? path : $"\\{shareName}\\{path.TrimStart('\\', '/')}";
                        results.Add(display);
                        liveHandles.Add((display, "Open", DateTimeOffset.UtcNow));
                    }
                }
            }
        }
        catch
        {
            // Ignore reflection mismatch across SMBLibrary minor versions
        }

        return results;
    }

    private static string FormatDuration(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds < 0) return "0s";
        if (elapsed.TotalHours >= 1) return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
        if (elapsed.TotalMinutes >= 1) return $"{elapsed.Minutes}m {elapsed.Seconds}s";
        return $"{elapsed.Seconds}s";
    }

    public (bool Success, string Message) UnbanIp(string ipAddress)
    {
        bool removed = _bruteForceTracker.Unban(ipAddress);
        if (removed)
        {
            _logger.LogInformation("[SECURITY] Administrator unbanned IP {IpAddress}.", ipAddress.Trim());
            return (true, $"Unbanned {ipAddress.Trim()}.");
        }

        return (true, $"{ipAddress.Trim()} was not banned.");
    }

    public (bool Success, string Message) UnbanAllIps()
    {
        int count = _bruteForceTracker.UnbanAll();
        if (count > 0)
        {
            _logger.LogInformation("[SECURITY] Administrator cleared {Count} auto-banned IP(s).", count);
        }
        return (true, count > 0 ? $"Cleared {count} auto-banned IP(s)." : "No active auto-bans.");
    }

    private void HandleNtlmAuthResult(object? authContext, string userName, NTStatus status)
    {
        var remoteEp = ResolveClientEndPoint(authContext) ?? _lastAcceptedEndPoint;
        if (remoteEp is null) return;

        if (status == NTStatus.STATUS_SUCCESS)
        {
            _bruteForceTracker.RecordSuccess(remoteEp.Address);
            return;
        }

        var settings = _currentConfig.Server;
        if (!settings.EnableAutoBan)
        {
            _logger.LogWarning("[SECURITY] Failed SMB login for user '{User}' from {RemoteEndPoint} ({Status})", userName, remoteEp, status);
            return;
        }

        var (newlyBanned, attempts, expiresAtUtc) = _bruteForceTracker.RecordFailure(
            remoteEp.Address,
            settings.AutoBanMaxAttempts,
            windowMinutes: 5,
            banDurationMinutes: settings.AutoBanDurationMinutes);

        if (attempts > 0)
        {
            _logger.LogWarning(
                "[SECURITY] Failed SMB login for user '{User}' from {RemoteEndPoint} ({Attempts}/{Max})",
                userName,
                remoteEp,
                attempts,
                settings.AutoBanMaxAttempts);
        }

        if (newlyBanned)
        {
            var normalizedIp = BruteForceTracker.NormalizeIp(remoteEp.Address) ?? remoteEp.Address.ToString();
            _logger.LogWarning(
                "[SECURITY] Auto-banned IP {IpAddress} for {Minutes} minute(s) after {Attempts} failed login attempts (expires {ExpiresAtUtc:HH:mm:ss} UTC).",
                normalizedIp,
                settings.AutoBanDurationMinutes,
                attempts,
                expiresAtUtc);

            try
            {
                _server?.TerminateConnection(remoteEp);
            }
            catch
            {
                // Ignore disconnect errors if client already closed socket
            }
        }
    }

    private static readonly FieldInfo? ServerConnManagerField =
        typeof(SMBServer).GetField("m_connectionManager", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? ConnMgrListField =
        typeof(SMBServer).Assembly.GetType("SMBLibrary.Server.ConnectionManager")
            ?.GetField("m_activeConnections", BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly PropertyInfo? ConnStateEndPointProp =
        typeof(SMBServer).Assembly.GetType("SMBLibrary.Server.ConnectionState")
            ?.GetProperty("ClientEndPoint", BindingFlags.Public | BindingFlags.Instance);
    private static readonly FieldInfo? ConnStateAuthCtxField =
        typeof(SMBServer).Assembly.GetType("SMBLibrary.Server.ConnectionState")
            ?.GetField("AuthenticationContext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
    private static readonly FieldInfo? GssMechanismContextField =
        typeof(GSSContext).GetField("MechanismContext", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private IPEndPoint? ResolveClientEndPoint(object? mechanismContext)
    {
        if (mechanismContext is null || _server is null) return null;
        try
        {
            var mgr = ServerConnManagerField?.GetValue(_server);
            if (mgr is null || ConnMgrListField?.GetValue(mgr) is not IEnumerable list) return null;

            // Snapshot references cleanly
            foreach (var conn in list.Cast<object>().ToArray())
            {
                var gssCtx = ConnStateAuthCtxField?.GetValue(conn) as GSSContext;
                var ctx = gssCtx is not null ? GssMechanismContextField?.GetValue(gssCtx) : null;
                if (ReferenceEquals(ctx, mechanismContext))
                {
                    return ConnStateEndPointProp?.GetValue(conn) as IPEndPoint;
                }
            }
        }
        catch
        {
            // Fall back to _lastAcceptedEndPoint safely
        }
        return null;
    }

    private (bool Found, bool IsEnabled, bool UseWindowsAuth) LookupUserAuth(string userName)
    {
        if (string.IsNullOrWhiteSpace(userName))
        {
            return (false, false, false);
        }

        var snapshot = _currentConfig;
        var user = snapshot.Users.FirstOrDefault(
            u => string.Equals(u.Username, userName.Trim(), StringComparison.OrdinalIgnoreCase));
        return user is null
            ? (false, false, false)
            : (true, user.IsEnabled, user.UseWindowsAuth);
    }

    private string? GetUserPassword(string userName)
    {
        var snapshot = _currentConfig;
        var user = snapshot.Users.FirstOrDefault(
            u => u.IsEnabled && !u.UseWindowsAuth && string.Equals(u.Username, userName, StringComparison.OrdinalIgnoreCase));
        return string.IsNullOrEmpty(user?.Password) ? null : user.Password;
    }

    private SMBShareCollection BuildShares(IEnumerable<ShareConfig> shareConfigs)
    {
        var shares = new SMBShareCollection();
        _mountedSharePaths.Clear();

        foreach (var cfg in shareConfigs.Where(s => s.IsEnabled))
        {
            var share = CreateFileSystemShare(cfg, out var normalizedPath);
            if (share is null) continue;

            shares.Add(share);
            _mountedSharePaths[share.Name] = normalizedPath;
            _logger.LogInformation("Mounted share '{ShareName}' -> '{LocalPath}'", share.Name, normalizedPath);
        }

        return shares;
    }

    private void SyncSharesLive(IEnumerable<ShareConfig> shareConfigs)
    {
        if (_activeShares is null) return;

        var desired = new Dictionary<string, (ShareConfig Config, string NormalizedPath)>(StringComparer.OrdinalIgnoreCase);
        foreach (var cfg in shareConfigs.Where(s => s.IsEnabled))
        {
            var normalizedPath = NormalizePath(cfg.LocalPath);
            if (string.IsNullOrWhiteSpace(cfg.Name) || string.IsNullOrEmpty(normalizedPath))
            {
                continue;
            }

            desired[cfg.Name.Trim()] = (cfg, normalizedPath);
        }

        lock (_activeShares)
        {
            for (int i = _activeShares.Count - 1; i >= 0; i--)
            {
                var existing = _activeShares[i];
                if (!desired.TryGetValue(existing.Name, out var target) ||
                    !_mountedSharePaths.TryGetValue(existing.Name, out var mountedPath) ||
                    !string.Equals(mountedPath, target.NormalizedPath, StringComparison.OrdinalIgnoreCase))
                {
                    _activeShares.RemoveAt(i);
                    _mountedSharePaths.Remove(existing.Name);
                    _logger.LogInformation("Unmounted share '{ShareName}' live.", existing.Name);
                }
            }

            foreach (var (name, target) in desired)
            {
                if (!_mountedSharePaths.ContainsKey(name))
                {
                    var share = CreateFileSystemShare(target.Config, out var normalizedPath);
                    if (share is not null)
                    {
                        _activeShares.Add(share);
                        _mountedSharePaths[share.Name] = normalizedPath;
                        _logger.LogInformation("Mounted share '{ShareName}' -> '{LocalPath}' live.", share.Name, normalizedPath);
                    }
                }
            }
        }
    }

    private FileSystemShare? CreateFileSystemShare(ShareConfig cfg, out string normalizedPath)
    {
        normalizedPath = NormalizePath(cfg.LocalPath);
        if (string.IsNullOrWhiteSpace(cfg.Name) || string.IsNullOrEmpty(normalizedPath))
        {
            return null;
        }

        var shareName = cfg.Name.Trim();
        Directory.CreateDirectory(normalizedPath);

        var rawStore = new NTDirectoryFileSystem(normalizedPath);
        var auditedStore = new ObservableFileStore(
            shareName,
            normalizedPath,
            rawStore,
            _transferStats,
            () => (long)_currentConfig.Server.MinFreeDiskGb * 1024L * 1024 * 1024,
            _logger,
            OnShareFileAccessed);
        var share = new FileSystemShare(shareName, auditedStore);

        share.AccessRequested += (_, args) =>
        {
            var latestShare = _currentConfig.Shares.FirstOrDefault(
                s => s.IsEnabled && string.Equals(s.Name.Trim(), shareName, StringComparison.OrdinalIgnoreCase));
            args.Allow = latestShare is not null &&
                         EvaluateAccess(latestShare, args.UserName, args.RequestedAccess, _currentConfig.Groups);
        };

        return share;
    }

    private static string NormalizePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return string.Empty;
        var normalizedPath = Path.GetFullPath(rawPath.Trim()).TrimEnd('\\', '/');
        if (normalizedPath.Length == 2 && normalizedPath[1] == ':')
        {
            normalizedPath += "\\";
        }
        return normalizedPath;
    }

    public static bool EvaluateAccess(ShareConfig share, string userName, FileAccess requestedAccess) =>
        EvaluateAccess(share, userName, requestedAccess, groups: null);

    /// <summary>
    /// Effective access combines direct per-user grants with grants made to
    /// groups the user belongs to (Windows-style allow union; see
    /// <see cref="ShareAccessEvaluator"/> for the exact rule).
    /// </summary>
    public static bool EvaluateAccess(
        ShareConfig share,
        string userName,
        FileAccess requestedAccess,
        IEnumerable<GroupConfig>? groups) =>
        ShareAccessEvaluator.IsAccessAllowed(
            share,
            userName,
            groups,
            needsWrite: requestedAccess.HasFlag(FileAccess.Write));

    public void Dispose()
    {
        Stop();
    }
}
