using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using OpenSMB.Service.Engine;
using OpenSMB.Service.Logging;
using SMBLibrary;
using SMBLibrary.Win32;
using Xunit;
using FileAttributes = SMBLibrary.FileAttributes;

namespace OpenSMB.Tests;

public sealed class ServiceEngineTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "OpenSMB_SvcTests_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void EvaluateAccess_EnforcesPerUserAndAllUserModes()
    {
        var customShare = new ShareConfig
        {
            Name = "Projects",
            AllowAllAuthenticatedRead = false,
            AllowAllAuthenticatedWrite = false,
            ReadOnlyUsers = { "viewer" },
            ReadWriteUsers = { "editor" }
        };

        Assert.False(OpenSmbServerEngine.EvaluateAccess(customShare, "", FileAccess.Read));
        Assert.False(OpenSmbServerEngine.EvaluateAccess(customShare, "stranger", FileAccess.Read));
        Assert.True(OpenSmbServerEngine.EvaluateAccess(customShare, "viewer", FileAccess.Read));
        Assert.False(OpenSmbServerEngine.EvaluateAccess(customShare, "viewer", FileAccess.Write));
        Assert.True(OpenSmbServerEngine.EvaluateAccess(customShare, "editor", FileAccess.Read));
        Assert.True(OpenSmbServerEngine.EvaluateAccess(customShare, "editor", FileAccess.Write));

        var allReadShare = new ShareConfig
        {
            Name = "Docs",
            AllowAllAuthenticatedRead = true,
            AllowAllAuthenticatedWrite = false,
            ReadWriteUsers = { "boss" }
        };

        Assert.True(OpenSmbServerEngine.EvaluateAccess(allReadShare, "anyone", FileAccess.Read));
        Assert.False(OpenSmbServerEngine.EvaluateAccess(allReadShare, "anyone", FileAccess.Write));
        Assert.True(OpenSmbServerEngine.EvaluateAccess(allReadShare, "boss", FileAccess.Write));
    }

    [Fact]
    public void EvaluateAccess_AppliesGroupPermissionsToMembers()
    {
        var groups = new[]
        {
            new GroupConfig { Name = "Editors", Members = { "alice" } },
            new GroupConfig { Name = "Viewers", Members = { "carol" } }
        };
        var share = new ShareConfig
        {
            Name = "Projects",
            AllowAllAuthenticatedRead = false,
            AllowAllAuthenticatedWrite = false,
            ReadWriteGroups = { "Editors" },
            ReadOnlyGroups = { "Viewers" }
        };

        Assert.True(OpenSmbServerEngine.EvaluateAccess(share, "alice", FileAccess.Write, groups));
        Assert.True(OpenSmbServerEngine.EvaluateAccess(share, "carol", FileAccess.Read, groups));
        Assert.False(OpenSmbServerEngine.EvaluateAccess(share, "carol", FileAccess.Write, groups));
        Assert.False(OpenSmbServerEngine.EvaluateAccess(share, "stranger", FileAccess.Read, groups));
    }

    [Fact]
    public void Engine_RefusesStartWithoutUsers()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var portMgr = new Port445Manager();
        using var engine = new OpenSmbServerEngine(store, portMgr, NullLogger<OpenSmbServerEngine>.Instance);

        var (ok, message) = engine.Start();

        Assert.False(ok);
        Assert.Contains("Initial setup required", message);
        Assert.True(engine.GetStatus().NeedsInitialSetup);
    }

    [Fact]
    public void ObservableFileStore_TracksReadAndWriteBytes()
    {
        Directory.CreateDirectory(_tempDir);
        var inner = new NTDirectoryFileSystem(_tempDir);
        var stats = new TransferStats();
        var store = new ObservableFileStore("TestShare", inner, stats, NullLogger.Instance);

        var sec = new SecurityContext("alice", "WORKGROUP", null, null, null);
        var createStatus = store.CreateFile(
            out var handle,
            out _,
            "sample.txt",
            AccessMask.GENERIC_READ | AccessMask.GENERIC_WRITE | AccessMask.DELETE,
            FileAttributes.Normal,
            ShareAccess.Read | ShareAccess.Write,
            CreateDisposition.FILE_OVERWRITE_IF,
            CreateOptions.FILE_NON_DIRECTORY_FILE,
            sec);

        Assert.Equal(NTStatus.STATUS_SUCCESS, createStatus);

        var payload = "Hello OpenSMB Audit!"u8.ToArray();
        var writeStatus = store.WriteFile(out var written, handle, 0, payload);
        Assert.Equal(NTStatus.STATUS_SUCCESS, writeStatus);
        Assert.Equal(payload.Length, written);

        var readStatus = store.ReadFile(out var readBytes, handle, 0, payload.Length);
        Assert.Equal(NTStatus.STATUS_SUCCESS, readStatus);
        Assert.Equal(payload, readBytes);

        Assert.Equal(payload.Length, stats.TotalBytesWritten);
        Assert.Equal(payload.Length, stats.TotalBytesRead);

        Assert.Equal(NTStatus.STATUS_SUCCESS, store.CloseFile(handle));
    }

    [Fact]
    public void Port445State_ReportsNotOwnedByOpenSmbOnUnusedHighPort()
    {
        var mgr = new Port445Manager();
        var state = mgr.InspectPort445(64445);

        Assert.False(state.IsPortBusy);
        Assert.False(state.IsOwnedByOpenSmb);
    }

    [Fact]
    public void TransferStats_UpdatesBandwidthLimitsWithoutThrowing()
    {
        var stats = new TransferStats();
        stats.UpdateLimits(10, 5);
        stats.AddRead(1024);
        stats.AddWritten(2048);

        Assert.Equal(1024, stats.TotalBytesRead);
        Assert.Equal(2048, stats.TotalBytesWritten);

        stats.UpdateLimits(0, 0);
        stats.AddRead(4096);
        Assert.Equal(5120, stats.TotalBytesRead);
    }

    [Fact]
    public void RollingFileLoggerProvider_ReloadsPersistedLogsAcrossRestarts()
    {
        var store = new ConfigStore(Path.Combine(_tempDir, "config.json"));
        var firstBuffer = new InMemoryLogBuffer();

        using (var provider1 = new RollingFileLoggerProvider(store, firstBuffer))
        {
            var logger = provider1.CreateLogger("RestartTest");
            logger.LogInformation("Persistent entry before service restart");
        }

        // Simulate service restart / update with a fresh buffer
        var restartedBuffer = new InMemoryLogBuffer();
        using var provider2 = new RollingFileLoggerProvider(store, restartedBuffer);
        var restoredLines = restartedBuffer.GetRecentLines();

        Assert.Contains(restoredLines, l => l.Contains("Persistent entry before service restart", StringComparison.Ordinal));
    }

    [Fact]
    public void BruteForceTracker_BansExpiresExemptsLoopbackAndUnbans()
    {
        var tracker = new BruteForceTracker();
        var t0 = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
        var attacker = System.Net.IPAddress.Parse("192.168.1.44");
        var mappedAttacker = System.Net.IPAddress.Parse("::ffff:192.168.1.44");

        // Loopback is always exempt
        for (int i = 0; i < 10; i++)
        {
            var (loopBanned, _, _) = tracker.RecordFailure(System.Net.IPAddress.Loopback, 3, 5, 15, t0);
            Assert.False(loopBanned);
        }
        Assert.False(tracker.IsBanned(System.Net.IPAddress.IPv6Loopback, out _, t0));

        // 3 failures within window trigger ban on 3rd attempt
        Assert.False(tracker.RecordFailure(attacker, 3, 5, 15, t0).NewlyBanned);
        Assert.False(tracker.RecordFailure(mappedAttacker, 3, 5, 15, t0.AddSeconds(10)).NewlyBanned);
        var third = tracker.RecordFailure(attacker, 3, 5, 15, t0.AddSeconds(20));
        Assert.True(third.NewlyBanned);
        Assert.Equal(3, third.Attempts);

        Assert.True(tracker.IsBanned(mappedAttacker, out var banRecord, t0.AddMinutes(5)));
        Assert.Equal("192.168.1.44", banRecord!.IpAddress);
        Assert.Single(tracker.GetActiveBans(t0.AddMinutes(5)));

        // Already banned should not fire NewlyBanned again
        Assert.False(tracker.RecordFailure(attacker, 3, 5, 15, t0.AddMinutes(6)).NewlyBanned);

        // Expires after 15 minutes
        Assert.False(tracker.IsBanned(attacker, out _, t0.AddSeconds(20).AddMinutes(16)));
        Assert.Empty(tracker.GetActiveBans(t0.AddSeconds(20).AddMinutes(16)));

        // Re-ban then test Unban + RecordSuccess + UnbanAll
        var secondIp = System.Net.IPAddress.Parse("10.0.0.9");
        tracker.RecordFailure(secondIp, 2, 5, 10, t0);
        tracker.RecordSuccess(secondIp); // resets count
        Assert.False(tracker.RecordFailure(secondIp, 2, 5, 10, t0.AddSeconds(5)).NewlyBanned);
        Assert.True(tracker.RecordFailure(secondIp, 2, 5, 10, t0.AddSeconds(6)).NewlyBanned);
        Assert.True(tracker.Unban("10.0.0.9"));
        Assert.False(tracker.IsBanned(secondIp, out _, t0.AddSeconds(7)));

        tracker.RecordFailure(attacker, 2, 5, 10, t0);
        tracker.RecordFailure(attacker, 2, 5, 10, t0.AddSeconds(1));
        Assert.Equal(1, tracker.UnbanAll());
        Assert.Empty(tracker.GetActiveBans(t0.AddSeconds(2)));
    }

    [Fact]
    public void ObservableFileStore_EnforcesLowDiskWriteProtectionWhileAllowingReads()
    {
        Directory.CreateDirectory(_tempDir);
        long minFreeBytes = 0;
        var inner = new NTDirectoryFileSystem(_tempDir);
        var stats = new TransferStats();
        var store = new ObservableFileStore("ProtectShare", _tempDir, inner, stats, () => minFreeBytes, NullLogger.Instance);
        var sec = new SecurityContext("alice", "WORKGROUP", null, null, null);

        // First create a readable file while threshold is disabled
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.CreateFile(
            out var seedHandle,
            out _,
            "existing.txt",
            AccessMask.GENERIC_READ | AccessMask.GENERIC_WRITE,
            FileAttributes.Normal,
            ShareAccess.Read | ShareAccess.Write,
            CreateDisposition.FILE_OVERWRITE_IF,
            CreateOptions.FILE_NON_DIRECTORY_FILE,
            sec));

        var initialBytes = "Existing data"u8.ToArray();
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.WriteFile(out _, seedHandle, 0, initialBytes));

        // Enable an impossibly high threshold (100 TB) so any real disk is below minimum free space
        minFreeBytes = 100L * 1024 * 1024 * 1024 * 1024;

        // Open handle WriteFile must be blocked with STATUS_DISK_FULL
        Assert.Equal(NTStatus.STATUS_DISK_FULL, store.WriteFile(out var blockedWritten, seedHandle, initialBytes.Length, "more"u8.ToArray()));
        Assert.Equal(0, blockedWritten);
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.CloseFile(seedHandle));

        // New write-intent CreateFile must fail with STATUS_DISK_FULL
        var newWriteCreate = store.CreateFile(
            out _,
            out _,
            "blocked.txt",
            AccessMask.GENERIC_WRITE,
            FileAttributes.Normal,
            ShareAccess.Read,
            CreateDisposition.FILE_CREATE,
            CreateOptions.FILE_NON_DIRECTORY_FILE,
            sec);
        Assert.Equal(NTStatus.STATUS_DISK_FULL, newWriteCreate);

        // Existing read-only open + ReadFile must continue working
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.CreateFile(
            out var readHandle,
            out _,
            "existing.txt",
            AccessMask.GENERIC_READ,
            FileAttributes.Normal,
            ShareAccess.Read,
            CreateDisposition.FILE_OPEN,
            CreateOptions.FILE_NON_DIRECTORY_FILE,
            sec));
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.ReadFile(out var readBack, readHandle, 0, initialBytes.Length));
        Assert.Equal(initialBytes, readBack);
        Assert.Equal(NTStatus.STATUS_SUCCESS, store.CloseFile(readHandle));
    }

    [Fact]
    public void HybridNtlmMechanism_AuthenticatesOpenSmbUsersOverSspiChallenge_AndBlocksUnimportedUsers()
    {
        var users = new Dictionary<string, (bool Enabled, bool WinAuth, string Password)>(StringComparer.OrdinalIgnoreCase)
        {
            ["alice"] = (true, false, "SecretPass!99"),
            ["win_disabled"] = (false, true, string.Empty)
        };

        var mech = new HybridNtlmMechanism(
            u => users.TryGetValue(u, out var entry) && entry.Enabled && !entry.WinAuth ? entry.Password : null,
            u => users.TryGetValue(u, out var entry) ? (true, entry.Enabled, entry.WinAuth) : (false, false, false));

        // 1. Valid custom OpenSMB user completes NTLMv2 handshake with matching session key
        var okClient = new SMBLibrary.Client.Authentication.NTLMAuthenticationClient(
            "WORKGROUP", "alice", "SecretPass!99", string.Empty, SMBLibrary.Client.AuthenticationMethod.NTLMv2);
        var type1 = okClient.InitializeSecurityContext(Array.Empty<byte>());
        object ctx = null!;
        Assert.Equal(NTStatus.SEC_I_CONTINUE_NEEDED, mech.AcceptSecurityContext(ref ctx, type1, out var type2));
        var type3 = okClient.InitializeSecurityContext(type2);
        Assert.Equal(NTStatus.STATUS_SUCCESS, mech.AcceptSecurityContext(ref ctx, type3, out _));

        var serverSessionKey = mech.GetContextAttribute(ctx, SMBLibrary.Authentication.GSSAPI.GSSAttributeName.SessionKey) as byte[];
        Assert.NotNull(serverSessionKey);
        Assert.Equal(okClient.GetSessionKey(), serverSessionKey);
        Assert.True(mech.DeleteSecurityContext(ref ctx));

        // 2. Wrong password fails cleanly
        var badClient = new SMBLibrary.Client.Authentication.NTLMAuthenticationClient(
            "WORKGROUP", "alice", "WrongPass!", string.Empty, SMBLibrary.Client.AuthenticationMethod.NTLMv2);
        object badCtx = null!;
        Assert.Equal(NTStatus.SEC_I_CONTINUE_NEEDED, mech.AcceptSecurityContext(ref badCtx, badClient.InitializeSecurityContext(Array.Empty<byte>()), out var badType2));
        Assert.Equal(NTStatus.STATUS_LOGON_FAILURE, mech.AcceptSecurityContext(ref badCtx, badClient.InitializeSecurityContext(badType2), out _));
        Assert.True(mech.DeleteSecurityContext(ref badCtx));

        // 3. Unimported or disabled Windows account is rejected before touching SSPI
        foreach (var deniedUser in new[] { "stranger_win_user", "win_disabled" })
        {
            var deniedClient = new SMBLibrary.Client.Authentication.NTLMAuthenticationClient(
                "WORKGROUP", deniedUser, "Anything123", string.Empty, SMBLibrary.Client.AuthenticationMethod.NTLMv2);
            object deniedCtx = null!;
            Assert.Equal(NTStatus.SEC_I_CONTINUE_NEEDED, mech.AcceptSecurityContext(ref deniedCtx, deniedClient.InitializeSecurityContext(Array.Empty<byte>()), out var dType2));
            Assert.Equal(NTStatus.STATUS_LOGON_FAILURE, mech.AcceptSecurityContext(ref deniedCtx, deniedClient.InitializeSecurityContext(dType2), out _));
            Assert.True(mech.DeleteSecurityContext(ref deniedCtx));
        }

        // 4. Full SPNEGO GSSProvider + AuditingNtlmMechanism regression test
        var auditEvents = new List<(string User, NTStatus Status)>();
        var audited = new AuditingNtlmMechanism(mech, (_, user, status) => auditEvents.Add((user, status)));
        var gss = new SMBLibrary.Authentication.GSSAPI.GSSProvider(audited);

        var spnegoClient = new SMBLibrary.Client.Authentication.NTLMAuthenticationClient(
            "WORKGROUP", "alice", "SecretPass!99", string.Empty, SMBLibrary.Client.AuthenticationMethod.NTLMv2);
        var initMsg = new SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationTokenInit
        {
            MechanismTypeList = new List<byte[]> { mech.Identifier },
            MechanismToken = spnegoClient.InitializeSecurityContext(Array.Empty<byte>())
        };

        SMBLibrary.Authentication.GSSAPI.GSSContext gssCtx = null!;
        Assert.Equal(NTStatus.SEC_I_CONTINUE_NEEDED, gss.AcceptSecurityContext(ref gssCtx, initMsg.GetBytes(true), out var spnegoOut1));
        var parsedChallenge = Assert.IsType<SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationTokenResponse>(
            SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationToken.ReadToken(spnegoOut1, 0, true));
        Assert.Equal(SMBLibrary.Authentication.GSSAPI.NegState.AcceptIncomplete, parsedChallenge.NegState);
        Assert.Empty(auditEvents); // Type 1 SEC_I_CONTINUE_NEEDED must NEVER count as failed login

        var respMsg = new SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationTokenResponse
        {
            ResponseToken = spnegoClient.InitializeSecurityContext(parsedChallenge.ResponseToken)
        };
        Assert.Equal(NTStatus.STATUS_SUCCESS, gss.AcceptSecurityContext(ref gssCtx, respMsg.GetBytes(), out var spnegoOut2));
        var parsedAccept = Assert.IsType<SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationTokenResponse>(
            SMBLibrary.Authentication.GSSAPI.SimpleProtectedNegotiationToken.ReadToken(spnegoOut2, 0, true));
        Assert.Equal(SMBLibrary.Authentication.GSSAPI.NegState.AcceptCompleted, parsedAccept.NegState);
        Assert.Single(auditEvents);
        Assert.Equal(("alice", NTStatus.STATUS_SUCCESS), auditEvents[0]);
        Assert.Equal(spnegoClient.GetSessionKey(), gss.GetContextAttribute(gssCtx, SMBLibrary.Authentication.GSSAPI.GSSAttributeName.SessionKey) as byte[]);
        Assert.True(gss.DeleteSecurityContext(ref gssCtx));
    }

    [Fact]
    public void WindowsAccountEnumerator_FiltersBuiltInSystemAccounts()
    {
        var accounts = WindowsAccountEnumerator.GetEnabledLocalAccounts();
        Assert.DoesNotContain(accounts, a => string.Equals(a.Username, "Guest", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(accounts, a => string.Equals(a.Username, "DefaultAccount", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(accounts, a => string.Equals(a.Username, "WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(accounts, a => a.Username.EndsWith("$", StringComparison.Ordinal));
    }

    [Fact]
    public void SessionAccessTracker_PinsLatestAccessAtTop_AndRetainsClosedHandles()
    {
        var tracker = new SessionAccessTracker();
        var t0 = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero);
        const string sessKey = "192.168.4.8:55001|123";

        // 1. Short-lived browse access recorded immediately before handle closes
        tracker.RecordImmediateAccess(sessKey, @"\Media\FolderA", "Read", t0);

        // 2. Movie file opened at t0+5s -> must be on top
        var s1 = tracker.ReconcileAndSnapshot(sessKey, new[]
        {
            (@"\Media\Movie.mkv", "Read", t0.AddSeconds(5))
        }, t0.AddSeconds(5));

        Assert.Equal(2, s1.Count);
        Assert.Equal(@"\Media\Movie.mkv", s1[0].Path);
        Assert.True(s1[0].IsOpen);
        Assert.Equal(@"\Media\FolderA", s1[1].Path);
        Assert.False(s1[1].IsOpen);

        // 3. New photo opened while Movie.mkv stays open -> Photo pins at top, Movie stays #2
        var s2 = tracker.ReconcileAndSnapshot(sessKey, new[]
        {
            (@"\Media\Movie.mkv", "Read", t0.AddSeconds(5)),
            (@"\Media\Photo.jpg", "Read/Write", t0.AddSeconds(10))
        }, t0.AddSeconds(10));

        Assert.Equal(3, s2.Count);
        Assert.Equal(@"\Media\Photo.jpg", s2[0].Path);
        Assert.Equal(@"\Media\Movie.mkv", s2[1].Path);
        Assert.Equal(@"\Media\FolderA", s2[2].Path);

        // 4. Photo closes -> remains pinned at top marked RECENT
        var s3 = tracker.ReconcileAndSnapshot(sessKey, new[]
        {
            (@"\Media\Movie.mkv", "Read", t0.AddSeconds(5))
        }, t0.AddSeconds(15));

        Assert.Equal(3, s3.Count);
        Assert.Equal(@"\Media\Photo.jpg", s3[0].Path);
        Assert.False(s3[0].IsOpen);
        Assert.Equal(0, s3[0].HandleCount);
        Assert.Equal(@"\Media\Movie.mkv", s3[1].Path);
        Assert.True(s3[1].IsOpen);

        // 5. Re-opening FolderA bumps FolderA straight to the top
        tracker.RecordImmediateAccess(sessKey, @"\Media\FolderA", "Read", t0.AddSeconds(20));
        var s4 = tracker.ReconcileAndSnapshot(sessKey, new[]
        {
            (@"\Media\Movie.mkv", "Read", t0.AddSeconds(5))
        }, t0.AddSeconds(21));

        Assert.Equal(@"\Media\FolderA", s4[0].Path);
        Assert.Equal(@"\Media\Photo.jpg", s4[1].Path);
        Assert.Equal(@"\Media\Movie.mkv", s4[2].Path);

        // 6. Pruning inactive sessions clears old keys
        tracker.PruneDisconnectedSessions(Array.Empty<string>());
        var s5 = tracker.ReconcileAndSnapshot(sessKey, Array.Empty<(string, string, DateTimeOffset)>(), t0.AddSeconds(30));
        Assert.Empty(s5);
    }
}
