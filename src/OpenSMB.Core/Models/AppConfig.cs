using System.Text.Json.Serialization;

namespace OpenSMB.Core.Models;

public sealed class AppConfig
{
    public ServerSettings Server { get; set; } = new();
    public List<UserConfig> Users { get; set; } = new();
    public List<GroupConfig> Groups { get; set; } = new();
    public List<ShareConfig> Shares { get; set; } = new();
}

public sealed class ServerSettings
{
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 445;
    public bool EnableSmb1 { get; set; } = false;
    public bool EnableSmb2 { get; set; } = true;
    public bool EnableSmb3 { get; set; } = true;
    public bool AutoFreePort445 { get; set; } = false;
    public int IdleTimeoutMinutes { get; set; } = 0;
    public bool EnableIpFilter { get; set; } = false;
    public List<string> AllowedIpRules { get; set; } = new();
    public List<string> BlockedIpRules { get; set; } = new();

    // Legacy v1.4 properties retained for seamless migration
    public string IpFilterMode { get; set; } = "Disabled";
    public List<string> IpRules { get; set; } = new();

    public double MaxReadMbPerSec { get; set; } = 0;
    public double MaxWriteMbPerSec { get; set; } = 0;
    public int MinFreeDiskGb { get; set; } = 0;
    public bool EnableAutoBan { get; set; } = true;
    public int AutoBanMaxAttempts { get; set; } = 5;
    public int AutoBanDurationMinutes { get; set; } = 15;
}

public sealed class UserConfig
{
    public string Username { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;

    /// <summary>
    /// Transient plaintext password used only in-memory by the server or when submitting a password change from the UI.
    /// Never persisted to disk or returned from GetConfig.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// DPAPI-encrypted password stored on disk in config.json.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string ProtectedPassword { get; set; } = string.Empty;

    public bool HasPassword { get; set; }
    public bool UseWindowsAuth { get; set; }
    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public string AuthTypeDisplay => UseWindowsAuth ? "Windows Account" : "OpenSMB Account";

    [JsonIgnore]
    public string PasswordDisplay => UseWindowsAuth
        ? "Windows Credentials"
        : HasPassword ? "Saved securely" : "Not Set";

    [JsonIgnore]
    public bool CanAuthenticate => IsEnabled && (UseWindowsAuth || HasPassword || !string.IsNullOrEmpty(Password));
}

/// <summary>
/// A named team of user accounts (local OpenSMB and/or imported Windows accounts),
/// modelled after Windows local groups: folder permissions can be granted to the
/// group once and then apply to every member. Membership is stored as usernames;
/// deleting a group never deletes its member accounts.
/// </summary>
public sealed class GroupConfig
{
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<string> Members { get; set; } = new();

    [JsonIgnore]
    public int MemberCount => Members?.Count ?? 0;

    [JsonIgnore]
    public string MembersDisplay => Members is { Count: > 0 }
        ? string.Join(", ", Members)
        : "(no members)";
}

public sealed class ShareConfig
{
    public string Name { get; set; } = string.Empty;
    public string LocalPath { get; set; } = string.Empty;
    public List<string> ReadOnlyUsers { get; set; } = new();
    public List<string> ReadWriteUsers { get; set; } = new();
    public List<string> ReadOnlyGroups { get; set; } = new();
    public List<string> ReadWriteGroups { get; set; } = new();
    public bool AllowAllAuthenticatedRead { get; set; } = true;
    public bool AllowAllAuthenticatedWrite { get; set; } = false;
    public bool IsEnabled { get; set; } = true;

    [JsonIgnore]
    public string SummaryAccess
    {
        get
        {
            int readCount = (ReadOnlyUsers?.Count ?? 0) + (ReadOnlyGroups?.Count ?? 0);
            int readWriteCount = (ReadWriteUsers?.Count ?? 0) + (ReadWriteGroups?.Count ?? 0);

            if (AllowAllAuthenticatedWrite)
            {
                return "All Users (Read/Write)";
            }

            if (AllowAllAuthenticatedRead)
            {
                return readWriteCount > 0
                    ? $"All Users (Read) + {readWriteCount} RW"
                    : "All Users (Read-Only)";
            }

            return $"Custom (R:{readCount} / RW:{readWriteCount})";
        }
    }

    [JsonIgnore]
    public string DriveFreeDisplay
    {
        get
        {
            try
            {
                if (string.IsNullOrWhiteSpace(LocalPath)) return "-";
                var root = Path.GetPathRoot(Path.GetFullPath(LocalPath.Trim()));
                if (string.IsNullOrWhiteSpace(root)) return "-";
                var drive = new DriveInfo(root);
                if (!drive.IsReady) return "Not ready";
                double freeGb = drive.AvailableFreeSpace / (1024d * 1024 * 1024);
                return freeGb >= 100
                    ? $"{freeGb:0} GB free"
                    : freeGb >= 1
                        ? $"{freeGb:0.0} GB free"
                        : $"{drive.AvailableFreeSpace / (1024d * 1024):0} MB free";
            }
            catch
            {
                return "-";
            }
        }
    }
}
