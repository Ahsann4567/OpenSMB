using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using OpenSMB.Core.Models;

namespace OpenSMB.Core.Security;

[SupportedOSPlatform("windows")]
public sealed class ConfigStore
{
    public const int FixedSmbPort = 445;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _gate = new();
    public string BaseDirectory { get; }
    public string ConfigFilePath { get; }
    public string LogsDirectory { get; }

    public ConfigStore(string? customPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            ConfigFilePath = customPath;
            BaseDirectory = Path.GetDirectoryName(customPath) ?? AppContext.BaseDirectory;
        }
        else
        {
            var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            BaseDirectory = Path.Combine(programData, "OpenSMB");
            ConfigFilePath = Path.Combine(BaseDirectory, "config.json");
        }

        LogsDirectory = Path.Combine(BaseDirectory, "logs");
    }

    public AppConfig LoadOrCreateDefault()
    {
        lock (_gate)
        {
            EnsureSecureDirectory(BaseDirectory);
            EnsureSecureDirectory(LogsDirectory);

            if (!File.Exists(ConfigFilePath))
            {
                var defaultConfig = CreateDefaultConfig();
                WriteSecuredFile(defaultConfig);
                return defaultConfig;
            }

            var json = File.ReadAllText(ConfigFilePath);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions) ?? CreateDefaultConfig();
            config.Server ??= new ServerSettings();
            config.Server.IpRules ??= new List<string>();
            config.Server.AllowedIpRules ??= new List<string>();
            config.Server.BlockedIpRules ??= new List<string>();

            // Migrate legacy v1.4 single-mode IpFilterMode + IpRules into hybrid Allowed/Blocked lists
            bool hasLegacyRules = config.Server.IpRules.Count > 0 &&
                                  config.Server.AllowedIpRules.Count == 0 &&
                                  config.Server.BlockedIpRules.Count == 0;
            if (hasLegacyRules && !string.Equals(config.Server.IpFilterMode, IpFilterModes.Disabled, StringComparison.OrdinalIgnoreCase))
            {
                config.Server.EnableIpFilter = true;
                if (string.Equals(config.Server.IpFilterMode, IpFilterModes.AllowList, StringComparison.OrdinalIgnoreCase))
                {
                    config.Server.AllowedIpRules = new List<string>(config.Server.IpRules);
                }
                else if (string.Equals(config.Server.IpFilterMode, IpFilterModes.BlockList, StringComparison.OrdinalIgnoreCase))
                {
                    config.Server.BlockedIpRules = new List<string>(config.Server.IpRules);
                }
            }

            if (string.IsNullOrWhiteSpace(config.Server.IpFilterMode))
            {
                config.Server.IpFilterMode = config.Server.EnableIpFilter ? IpFilterModes.Hybrid : IpFilterModes.Disabled;
            }
            config.Users ??= new List<UserConfig>();
            config.Groups ??= new List<GroupConfig>();
            config.Shares ??= new List<ShareConfig>();
            foreach (var group in config.Groups)
            {
                group.Members ??= new List<string>();
            }
            foreach (var share in config.Shares)
            {
                share.ReadOnlyUsers ??= new List<string>();
                share.ReadWriteUsers ??= new List<string>();
                share.ReadOnlyGroups ??= new List<string>();
                share.ReadWriteGroups ??= new List<string>();
            }
            config.Server.Port = FixedSmbPort;
            config.Server.MinFreeDiskGb = Math.Max(0, config.Server.MinFreeDiskGb);
            if (config.Server.AutoBanMaxAttempts <= 0) config.Server.AutoBanMaxAttempts = 5;
            if (config.Server.AutoBanDurationMinutes <= 0) config.Server.AutoBanDurationMinutes = 15;

            bool needsMigrationSave = false;
            foreach (var user in config.Users)
            {
                if (user.UseWindowsAuth)
                {
                    user.Password = string.Empty;
                    user.ProtectedPassword = string.Empty;
                    user.HasPassword = false;
                    continue;
                }

                if (!string.IsNullOrEmpty(user.ProtectedPassword))
                {
                    try
                    {
                        user.Password = DpapiProtector.Unprotect(user.ProtectedPassword);
                        user.HasPassword = !string.IsNullOrEmpty(user.Password);
                    }
                    catch
                    {
                        user.Password = string.Empty;
                        user.HasPassword = false;
                    }
                }
                else if (!string.IsNullOrEmpty(user.Password))
                {
                    // Migrate legacy plaintext password to DPAPI
                    user.ProtectedPassword = DpapiProtector.Protect(user.Password);
                    user.HasPassword = true;
                    needsMigrationSave = true;
                }
                else
                {
                    user.HasPassword = false;
                }
            }

            if (needsMigrationSave)
            {
                WriteSecuredFile(config);
            }
            else
            {
                EnsureSecureFile(ConfigFilePath);
            }

            return config;
        }
    }

    public AppConfig Save(AppConfig incomingConfig)
    {
        lock (_gate)
        {
            EnsureSecureDirectory(BaseDirectory);
            EnsureSecureDirectory(LogsDirectory);

            var existing = LoadExistingProtectedMap();

            var normalized = new AppConfig
            {
                Server = new ServerSettings
                {
                    BindAddress = string.IsNullOrWhiteSpace(incomingConfig.Server?.BindAddress)
                        ? "0.0.0.0"
                        : incomingConfig.Server.BindAddress.Trim(),
                    Port = FixedSmbPort,
                    EnableSmb1 = incomingConfig.Server?.EnableSmb1 ?? false,
                    EnableSmb2 = incomingConfig.Server?.EnableSmb2 ?? true,
                    EnableSmb3 = incomingConfig.Server?.EnableSmb3 ?? true,
                    AutoFreePort445 = incomingConfig.Server?.AutoFreePort445 ?? false,
                    IdleTimeoutMinutes = Math.Max(0, incomingConfig.Server?.IdleTimeoutMinutes ?? 0),
                    EnableIpFilter = incomingConfig.Server?.EnableIpFilter ?? false,
                    AllowedIpRules = CleanRuleList(incomingConfig.Server?.AllowedIpRules),
                    BlockedIpRules = CleanRuleList(incomingConfig.Server?.BlockedIpRules),
                    IpFilterMode = (incomingConfig.Server?.EnableIpFilter ?? false) ? IpFilterModes.Hybrid : IpFilterModes.Disabled,
                    IpRules = new List<string>(),
                    MaxReadMbPerSec = Math.Max(0, incomingConfig.Server?.MaxReadMbPerSec ?? 0),
                    MaxWriteMbPerSec = Math.Max(0, incomingConfig.Server?.MaxWriteMbPerSec ?? 0),
                    MinFreeDiskGb = Math.Max(0, incomingConfig.Server?.MinFreeDiskGb ?? 0),
                    EnableAutoBan = incomingConfig.Server?.EnableAutoBan ?? true,
                    AutoBanMaxAttempts = Math.Clamp(incomingConfig.Server?.AutoBanMaxAttempts ?? 5, 2, 50),
                    AutoBanDurationMinutes = Math.Clamp(incomingConfig.Server?.AutoBanDurationMinutes ?? 15, 1, 1440)
                },
                Users = new List<UserConfig>(),
                Groups = new List<GroupConfig>(),
                Shares = new List<ShareConfig>()
            };

            foreach (var u in incomingConfig.Users ?? Enumerable.Empty<UserConfig>())
            {
                var username = (u.Username ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(username))
                {
                    continue;
                }

                string protectedPwd = string.Empty;
                string plainPwd = string.Empty;

                if (!u.UseWindowsAuth)
                {
                    if (!string.IsNullOrEmpty(u.Password))
                    {
                        plainPwd = u.Password;
                        protectedPwd = DpapiProtector.Protect(plainPwd);
                    }
                    else if (u.HasPassword && existing.TryGetValue(username, out var oldProtected) && !string.IsNullOrEmpty(oldProtected))
                    {
                        protectedPwd = oldProtected;
                        plainPwd = DpapiProtector.Unprotect(oldProtected);
                    }
                    else if (!string.IsNullOrEmpty(u.ProtectedPassword))
                    {
                        protectedPwd = u.ProtectedPassword;
                        plainPwd = DpapiProtector.Unprotect(protectedPwd);
                    }
                }

                normalized.Users.Add(new UserConfig
                {
                    Username = username,
                    FullName = (u.FullName ?? string.Empty).Trim(),
                    Password = plainPwd,
                    ProtectedPassword = protectedPwd,
                    HasPassword = !u.UseWindowsAuth && !string.IsNullOrEmpty(plainPwd),
                    UseWindowsAuth = u.UseWindowsAuth,
                    IsEnabled = u.IsEnabled
                });
            }

            var validUsernames = normalized.Users
                .Select(u => u.Username)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Normalize groups: unique names, members pruned to existing accounts
            // (so deleting a user automatically cleans up their memberships).
            var seenGroupNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in incomingConfig.Groups ?? Enumerable.Empty<GroupConfig>())
            {
                var groupName = (g.Name ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(groupName) || !seenGroupNames.Add(groupName))
                {
                    continue;
                }

                normalized.Groups.Add(new GroupConfig
                {
                    Name = groupName,
                    Description = (g.Description ?? string.Empty).Trim(),
                    Members = (g.Members ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x) && validUsernames.Contains(x.Trim()))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList()
                });
            }

            var validGroupNames = normalized.Groups
                .Select(g => g.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var s in incomingConfig.Shares ?? Enumerable.Empty<ShareConfig>())
            {
                var name = (s.Name ?? string.Empty).Trim();
                var path = (s.LocalPath ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(path))
                {
                    continue;
                }

                normalized.Shares.Add(new ShareConfig
                {
                    Name = name,
                    LocalPath = path,
                    ReadOnlyUsers = (s.ReadOnlyUsers ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x) && validUsernames.Contains(x.Trim()))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ReadWriteUsers = (s.ReadWriteUsers ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x) && validUsernames.Contains(x.Trim()))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ReadOnlyGroups = (s.ReadOnlyGroups ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x) && validGroupNames.Contains(x.Trim()))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    ReadWriteGroups = (s.ReadWriteGroups ?? new List<string>())
                        .Where(x => !string.IsNullOrWhiteSpace(x) && validGroupNames.Contains(x.Trim()))
                        .Select(x => x.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    AllowAllAuthenticatedRead = s.AllowAllAuthenticatedRead,
                    AllowAllAuthenticatedWrite = s.AllowAllAuthenticatedWrite,
                    IsEnabled = s.IsEnabled
                });
            }

            WriteSecuredFile(normalized);
            return normalized;
        }
    }

    public static AppConfig SanitizeForClient(AppConfig source)
    {
        return new AppConfig
        {
            Server = new ServerSettings
            {
                BindAddress = source.Server.BindAddress,
                Port = FixedSmbPort,
                EnableSmb1 = source.Server.EnableSmb1,
                EnableSmb2 = source.Server.EnableSmb2,
                EnableSmb3 = source.Server.EnableSmb3,
                AutoFreePort445 = source.Server.AutoFreePort445,
                IdleTimeoutMinutes = source.Server.IdleTimeoutMinutes,
                EnableIpFilter = source.Server.EnableIpFilter,
                AllowedIpRules = new List<string>(source.Server.AllowedIpRules ?? new List<string>()),
                BlockedIpRules = new List<string>(source.Server.BlockedIpRules ?? new List<string>()),
                IpFilterMode = source.Server.IpFilterMode,
                IpRules = new List<string>(source.Server.IpRules ?? new List<string>()),
                MaxReadMbPerSec = source.Server.MaxReadMbPerSec,
                MaxWriteMbPerSec = source.Server.MaxWriteMbPerSec,
                MinFreeDiskGb = source.Server.MinFreeDiskGb,
                EnableAutoBan = source.Server.EnableAutoBan,
                AutoBanMaxAttempts = source.Server.AutoBanMaxAttempts,
                AutoBanDurationMinutes = source.Server.AutoBanDurationMinutes
            },
            Users = source.Users.Select(u => new UserConfig
            {
                Username = u.Username,
                FullName = u.FullName,
                Password = string.Empty,
                ProtectedPassword = string.Empty,
                HasPassword = !u.UseWindowsAuth && (u.HasPassword || !string.IsNullOrEmpty(u.Password) || !string.IsNullOrEmpty(u.ProtectedPassword)),
                UseWindowsAuth = u.UseWindowsAuth,
                IsEnabled = u.IsEnabled
            }).ToList(),
            Groups = (source.Groups ?? new List<GroupConfig>()).Select(g => new GroupConfig
            {
                Name = g.Name,
                Description = g.Description,
                Members = new List<string>(g.Members ?? new List<string>())
            }).ToList(),
            Shares = source.Shares.Select(s => new ShareConfig
            {
                Name = s.Name,
                LocalPath = s.LocalPath,
                ReadOnlyUsers = new List<string>(s.ReadOnlyUsers),
                ReadWriteUsers = new List<string>(s.ReadWriteUsers),
                ReadOnlyGroups = new List<string>(s.ReadOnlyGroups ?? new List<string>()),
                ReadWriteGroups = new List<string>(s.ReadWriteGroups ?? new List<string>()),
                AllowAllAuthenticatedRead = s.AllowAllAuthenticatedRead,
                AllowAllAuthenticatedWrite = s.AllowAllAuthenticatedWrite,
                IsEnabled = s.IsEnabled
            }).ToList()
        };
    }

    private static List<string> CleanRuleList(IEnumerable<string>? rules) =>
        (rules ?? Enumerable.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private Dictionary<string, string> LoadExistingProtectedMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(ConfigFilePath))
        {
            return map;
        }

        try
        {
            var json = File.ReadAllText(ConfigFilePath);
            var existing = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (existing?.Users is null) return map;

            foreach (var u in existing.Users)
            {
                if (string.IsNullOrWhiteSpace(u.Username)) continue;
                if (!string.IsNullOrEmpty(u.ProtectedPassword))
                {
                    map[u.Username] = u.ProtectedPassword;
                }
                else if (!string.IsNullOrEmpty(u.Password))
                {
                    map[u.Username] = DpapiProtector.Protect(u.Password);
                }
            }
        }
        catch
        {
            // Ignore malformed prior file; incoming save will overwrite cleanly.
        }

        return map;
    }

    private void WriteSecuredFile(AppConfig inMemoryConfig)
    {
        // Never write plaintext Password property to disk
        var diskConfig = new AppConfig
        {
            Server = inMemoryConfig.Server,
            Users = inMemoryConfig.Users.Select(u => new UserConfig
            {
                Username = u.Username,
                FullName = u.FullName,
                Password = string.Empty,
                ProtectedPassword = u.UseWindowsAuth
                    ? string.Empty
                    : string.IsNullOrEmpty(u.ProtectedPassword) && !string.IsNullOrEmpty(u.Password)
                        ? DpapiProtector.Protect(u.Password)
                        : u.ProtectedPassword,
                HasPassword = !u.UseWindowsAuth && (u.HasPassword || !string.IsNullOrEmpty(u.Password) || !string.IsNullOrEmpty(u.ProtectedPassword)),
                UseWindowsAuth = u.UseWindowsAuth,
                IsEnabled = u.IsEnabled
            }).ToList(),
            Groups = inMemoryConfig.Groups ?? new List<GroupConfig>(),
            Shares = inMemoryConfig.Shares
        };

        var tmpPath = ConfigFilePath + ".tmp";
        var json = JsonSerializer.Serialize(diskConfig, JsonOptions);
        File.WriteAllText(tmpPath, json);
        EnsureSecureFile(tmpPath);
        File.Move(tmpPath, ConfigFilePath, overwrite: true);
        EnsureSecureFile(ConfigFilePath);
    }

    public static void EnsureSecureDirectory(string directoryPath)
    {
        var dirInfo = Directory.CreateDirectory(directoryPath);
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.AddAccessRule(new FileSystemAccessRule(
                admins,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(
                system,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));

            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator) &&
                identity.User is not null &&
                !identity.IsSystem)
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    identity.User,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }

            dirInfo.SetAccessControl(security);
        }
        catch
        {
            // Best effort if running unprivileged in unit tests
        }
    }

    private static void EnsureSecureFile(string filePath)
    {
        try
        {
            var fileInfo = new FileInfo(filePath);
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));

            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            if (!principal.IsInRole(WindowsBuiltInRole.Administrator) &&
                identity.User is not null &&
                !identity.IsSystem)
            {
                security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
            }

            fileInfo.SetAccessControl(security);
        }
        catch
        {
            // Best effort if running unprivileged
        }
    }

    private static AppConfig CreateDefaultConfig()
    {
        return new AppConfig
        {
            Server = new ServerSettings
            {
                BindAddress = "0.0.0.0",
                Port = FixedSmbPort,
                EnableSmb1 = false,
                EnableSmb2 = true,
                EnableSmb3 = true,
                AutoFreePort445 = false
            },
            Users = new List<UserConfig>(),
            Shares = new List<ShareConfig>()
        };
    }
}
