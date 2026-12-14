using System.Net;
using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using Xunit;

namespace OpenSMB.Tests;

public sealed class CoreSecurityTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OpenSMB_Tests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void DpapiProtector_RoundTripsSecret()
    {
        const string secret = "My#Secret!2026";
        var protectedText = DpapiProtector.Protect(secret);

        Assert.StartsWith("dpapi:", protectedText);
        Assert.NotEqual(secret, protectedText);
        Assert.Equal(secret, DpapiProtector.Unprotect(protectedText));
    }

    [Fact]
    public void ConfigStore_DefaultHasNoUsersAndNoShares()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var cfg = store.LoadOrCreateDefault();

        Assert.Empty(cfg.Users);
        Assert.Empty(cfg.Shares);
        Assert.Equal(ConfigStore.FixedSmbPort, cfg.Server.Port);
    }

    [Fact]
    public void ConfigStore_EncryptsOnDisk_SanitizesClient_AndPreservesPassword()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var store = new ConfigStore(path);
        var cfg = store.LoadOrCreateDefault();

        cfg.Users.Add(new UserConfig
        {
            Username = "alice",
            FullName = "Alice Smith",
            Password = "StrongPassword!1",
            IsEnabled = true
        });
        cfg.Shares.Add(new ShareConfig
        {
            Name = "Media",
            LocalPath = Path.Combine(_tempDir, "Media"),
            ReadOnlyUsers = { "alice" },
            AllowAllAuthenticatedRead = false,
            AllowAllAuthenticatedWrite = false,
            IsEnabled = true
        });

        var saved = store.Save(cfg);
        var rawJson = File.ReadAllText(path);

        Assert.DoesNotContain("StrongPassword!1", rawJson);
        Assert.Contains("dpapi:", rawJson);

        var clientView = ConfigStore.SanitizeForClient(saved);
        Assert.Equal(string.Empty, clientView.Users[0].Password);
        Assert.Equal(string.Empty, clientView.Users[0].ProtectedPassword);
        Assert.True(clientView.Users[0].HasPassword);
        Assert.Equal("Alice Smith", clientView.Users[0].FullName);

        // Update FullName without re-sending password; existing DPAPI secret must remain intact
        clientView.Users[0].FullName = "Alice M. Smith";
        store.Save(clientView);

        var reloaded = store.LoadOrCreateDefault();
        Assert.Equal("Alice M. Smith", reloaded.Users[0].FullName);
        Assert.Equal("StrongPassword!1", reloaded.Users[0].Password);
    }

    [Theory]
    [InlineData("Disabled", new[] { "10.0.0.1" }, "192.168.1.55", true)]
    [InlineData("AllowList", new[] { "192.168.1.0/24" }, "192.168.1.42", true)]
    [InlineData("AllowList", new[] { "192.168.1.0/24" }, "192.168.2.42", false)]
    [InlineData("AllowList", new[] { "192.168.1.50" }, "192.168.1.50", true)]
    [InlineData("BlockList", new[] { "192.168.1.99" }, "192.168.1.99", false)]
    [InlineData("BlockList", new[] { "10.0.0.0/8" }, "192.168.1.10", true)]
    [InlineData("AllowList", new[] { "10.0.0.1" }, "127.0.0.1", true)] // loopback always allowed
    public void IpFilterEvaluator_EvaluatesSingleAndCidrCorrectly(string mode, string[] rules, string ipText, bool expected)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expected, IpFilterEvaluator.IsAllowed(ip, mode, rules));
    }

    [Theory]
    [InlineData("192.168.1.0/24", true)]
    [InlineData("10.0.0.5", true)]
    [InlineData("fe80::/10", true)]
    [InlineData("999.999.1.1", false)]
    [InlineData("192.168.1.0/33", false)]
    [InlineData("", false)]
    public void IpFilterEvaluator_ValidatesRuleSyntax(string rule, bool expected)
    {
        Assert.Equal(expected, IpFilterEvaluator.IsValidRule(rule));
    }

    [Fact]
    public void ConfigStore_PrunesStaleSharePermissionsOnSave()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var cfg = store.LoadOrCreateDefault();

        cfg.Users.Add(new UserConfig { Username = "alice", Password = "Password!1", IsEnabled = true });
        cfg.Shares.Add(new ShareConfig
        {
            Name = "Team",
            LocalPath = Path.Combine(_tempDir, "Team"),
            ReadOnlyUsers = { "alice", "deleted_user" },
            ReadWriteUsers = { "ghost_user" },
            AllowAllAuthenticatedRead = false
        });

        var saved = store.Save(cfg);
        Assert.Single(saved.Shares[0].ReadOnlyUsers);
        Assert.Equal("alice", saved.Shares[0].ReadOnlyUsers[0]);
        Assert.Empty(saved.Shares[0].ReadWriteUsers);
    }

    [Fact]
    public void ConfigStore_PersistsGroups_AndPrunesStaleMembersAndGroupGrants()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var cfg = store.LoadOrCreateDefault();

        cfg.Users.Add(new UserConfig { Username = "alice", Password = "Password!1", IsEnabled = true });
        cfg.Users.Add(new UserConfig { Username = "winuser", UseWindowsAuth = true, IsEnabled = true });
        cfg.Groups.Add(new GroupConfig
        {
            Name = "Editors",
            Description = "Content team",
            Members = { "alice", "winuser", "deleted_user" }
        });
        cfg.Groups.Add(new GroupConfig { Name = "editors", Members = { "alice" } }); // duplicate name, dropped
        cfg.Shares.Add(new ShareConfig
        {
            Name = "Team",
            LocalPath = Path.Combine(_tempDir, "Team"),
            ReadWriteGroups = { "Editors", "GhostGroup" },
            ReadOnlyGroups = { "Editors" },
            AllowAllAuthenticatedRead = false
        });

        var saved = store.Save(cfg);

        var group = Assert.Single(saved.Groups);
        Assert.Equal("Editors", group.Name);
        Assert.Equal(new[] { "alice", "winuser" }, group.Members);
        Assert.Equal(new[] { "Editors" }, saved.Shares[0].ReadWriteGroups);
        Assert.Equal(new[] { "Editors" }, saved.Shares[0].ReadOnlyGroups);

        // Groups survive a reload and are visible to the sanitized client view
        var reloaded = new ConfigStore(Path.Combine(_tempDir, "config.json")).LoadOrCreateDefault();
        Assert.Single(reloaded.Groups);
        Assert.Equal(2, reloaded.Groups[0].MemberCount);

        var sanitized = ConfigStore.SanitizeForClient(reloaded);
        Assert.Single(sanitized.Groups);
        Assert.Equal(new[] { "Editors" }, sanitized.Shares[0].ReadWriteGroups);
    }

    [Fact]
    public void ConfigBackupService_RoundTripsGroups()
    {
        var cfg = new AppConfig
        {
            Users = { new UserConfig { Username = "alice", Password = "BackupUser!99", IsEnabled = true } },
            Groups = { new GroupConfig { Name = "Editors", Description = "Content team", Members = { "alice" } } },
            Shares = { new ShareConfig { Name = "Work", LocalPath = @"D:\Work", ReadWriteGroups = { "Editors" } } }
        };

        var backupJson = ConfigBackupService.ExportToJson(cfg, "StrongPass!2026");
        var restored = ConfigBackupService.ImportFromJson(backupJson, "StrongPass!2026");

        var group = Assert.Single(restored.Groups);
        Assert.Equal("Editors", group.Name);
        Assert.Equal(new[] { "alice" }, group.Members);
        Assert.Equal(new[] { "Editors" }, restored.Shares[0].ReadWriteGroups);
    }

    [Fact]
    public void IpFilterEvaluator_HybridAllowAndBlockRules_BlockTakesPrecedence()
    {
        var allowed = new[] { "192.168.1.0/24" };
        var blocked = new[] { "192.168.1.50" };

        Assert.True(IpFilterEvaluator.IsAllowed(IPAddress.Parse("192.168.1.25"), true, allowed, blocked));
        Assert.False(IpFilterEvaluator.IsAllowed(IPAddress.Parse("192.168.1.50"), true, allowed, blocked));
        Assert.False(IpFilterEvaluator.IsAllowed(IPAddress.Parse("10.0.0.10"), true, allowed, blocked));
        Assert.True(IpFilterEvaluator.IsAllowed(IPAddress.Loopback, true, allowed, blocked));

        // Empty allowed list with blocked entries permits everyone except blocked IPs
        Assert.True(IpFilterEvaluator.IsAllowed(IPAddress.Parse("10.0.0.10"), true, Array.Empty<string>(), blocked));
        Assert.False(IpFilterEvaluator.IsAllowed(IPAddress.Parse("192.168.1.50"), true, Array.Empty<string>(), blocked));

        // Disabled filter allows everything
        Assert.True(IpFilterEvaluator.IsAllowed(IPAddress.Parse("192.168.1.50"), false, allowed, blocked));
    }

    [Fact]
    public void ConfigStore_MigratesLegacyIpFilterRulesToHybridModel()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "legacy-config.json");
        File.WriteAllText(path, """
        {
          "Server": {
            "IpFilterMode": "AllowList",
            "IpRules": ["192.168.10.0/24"]
          }
        }
        """);

        var store = new ConfigStore(path);
        var loaded = store.LoadOrCreateDefault();

        Assert.True(loaded.Server.EnableIpFilter);
        Assert.Equal(new[] { "192.168.10.0/24" }, loaded.Server.AllowedIpRules);
        Assert.Empty(loaded.Server.BlockedIpRules);
    }

    [Fact]
    public void ConfigBackupService_RoundTripsAndRejectsWrongPassphrase()
    {
        var cfg = new AppConfig
        {
            Server = new ServerSettings
            {
                MaxReadMbPerSec = 300,
                MaxWriteMbPerSec = 150,
                MinFreeDiskGb = 10,
                EnableAutoBan = true,
                AutoBanMaxAttempts = 4,
                AutoBanDurationMinutes = 30,
                EnableIpFilter = true,
                AllowedIpRules = { "192.168.1.0/24" },
                BlockedIpRules = { "192.168.1.50" }
            },
            Users = { new UserConfig { Username = "yeasir", FullName = "Yeasir", Password = "BackupUser!99", IsEnabled = true } },
            Shares = { new ShareConfig { Name = "Work", LocalPath = @"D:\Work", ReadWriteUsers = { "yeasir" } } }
        };

        var backupJson = ConfigBackupService.ExportToJson(cfg, "StrongPass!2026");
        Assert.DoesNotContain("BackupUser!99", backupJson);

        var restored = ConfigBackupService.ImportFromJson(backupJson, "StrongPass!2026");
        Assert.Equal("BackupUser!99", restored.Users[0].Password);
        Assert.Equal(300, restored.Server.MaxReadMbPerSec);
        Assert.Equal(150, restored.Server.MaxWriteMbPerSec);
        Assert.Equal(10, restored.Server.MinFreeDiskGb);
        Assert.True(restored.Server.EnableAutoBan);
        Assert.Equal(4, restored.Server.AutoBanMaxAttempts);
        Assert.Equal(30, restored.Server.AutoBanDurationMinutes);
        Assert.True(restored.Server.EnableIpFilter);
        Assert.Contains("192.168.1.0/24", restored.Server.AllowedIpRules);
        Assert.Contains("192.168.1.50", restored.Server.BlockedIpRules);
        Assert.Equal("Work", restored.Shares[0].Name);

        Assert.Throws<UnauthorizedAccessException>(() => ConfigBackupService.ImportFromJson(backupJson, "WrongPass"));
    }

    [Fact]
    public void ConfigStore_PersistsAndNormalizesLowDiskAndAutoBanSettings()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var loaded = store.LoadOrCreateDefault();
        loaded.Server.MinFreeDiskGb = -5;
        loaded.Server.EnableAutoBan = false;
        loaded.Server.AutoBanMaxAttempts = 1;
        loaded.Server.AutoBanDurationMinutes = 9999;
        loaded.Server.MaxReadMbPerSec = 1000;
        store.Save(loaded);

        var reloaded = new ConfigStore(Path.Combine(_tempDir, "config.json")).LoadOrCreateDefault();
        Assert.Equal(0, reloaded.Server.MinFreeDiskGb);
        Assert.False(reloaded.Server.EnableAutoBan);
        Assert.Equal(2, reloaded.Server.AutoBanMaxAttempts);
        Assert.Equal(1440, reloaded.Server.AutoBanDurationMinutes);
        Assert.Equal(1000, reloaded.Server.MaxReadMbPerSec);
    }

    [Fact]
    public void ConfigStore_AndBackup_SupportWindowsAuthUsersWithoutPasswords()
    {
        var path = Path.Combine(_tempDir, "config.json");
        var store = new ConfigStore(path);
        var cfg = store.LoadOrCreateDefault();
        cfg.Users.Add(new UserConfig
        {
            Username = "winuser",
            FullName = "Windows User",
            Password = "IgnoredSecretShouldNotPersist",
            UseWindowsAuth = true,
            IsEnabled = true
        });
        cfg.Shares.Add(new ShareConfig
        {
            Name = "WinShare",
            LocalPath = _tempDir,
            AllowAllAuthenticatedRead = false,
            ReadWriteUsers = { "winuser" }
        });

        var saved = store.Save(cfg);
        Assert.Single(saved.Users);
        Assert.True(saved.Users[0].UseWindowsAuth);
        Assert.Equal(string.Empty, saved.Users[0].Password);
        Assert.Equal(string.Empty, saved.Users[0].ProtectedPassword);
        Assert.False(saved.Users[0].HasPassword);
        Assert.True(saved.Users[0].CanAuthenticate);
        Assert.Equal("Windows Account", saved.Users[0].AuthTypeDisplay);
        Assert.Equal("Windows Credentials", saved.Users[0].PasswordDisplay);
        Assert.Contains("winuser", saved.Shares[0].ReadWriteUsers);

        var reloadedFromDisk = new ConfigStore(path).LoadOrCreateDefault();
        Assert.Single(reloadedFromDisk.Users);
        Assert.True(reloadedFromDisk.Users[0].UseWindowsAuth);
        Assert.False(reloadedFromDisk.Users[0].HasPassword);
        Assert.True(reloadedFromDisk.Users[0].CanAuthenticate);
        Assert.Equal("Windows Account", reloadedFromDisk.Users[0].AuthTypeDisplay);
        Assert.Equal("Windows Credentials", reloadedFromDisk.Users[0].PasswordDisplay);

        var clientView = ConfigStore.SanitizeForClient(reloadedFromDisk);
        Assert.True(clientView.Users[0].UseWindowsAuth);
        Assert.False(clientView.Users[0].HasPassword);
        Assert.True(clientView.Users[0].CanAuthenticate);

        var backupJson = ConfigBackupService.ExportToJson(saved, "Pass!2026");
        var restored = ConfigBackupService.ImportFromJson(backupJson, "Pass!2026");
        Assert.True(restored.Users[0].UseWindowsAuth);
        Assert.Equal(string.Empty, restored.Users[0].Password);
        Assert.False(restored.Users[0].HasPassword);
    }
}
