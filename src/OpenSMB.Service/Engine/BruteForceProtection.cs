using System.Collections.Concurrent;
using System.Net;
using OpenSMB.Core.Models;
using SMBLibrary;
using SMBLibrary.Authentication.GSSAPI;
using SMBLibrary.Authentication.NTLM;

namespace OpenSMB.Service.Engine;

public sealed record AutoBanRecord(
    string IpAddress,
    int FailedAttempts,
    DateTimeOffset BannedAtUtc,
    DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Tracks failed authentication attempts per remote IP and enforces temporary auto-bans.
/// Loopback addresses are always exempt.
/// </summary>
public sealed class BruteForceTracker
{
    private sealed class FailureWindow
    {
        public int Count;
        public DateTimeOffset WindowStartUtc;
    }

    private readonly ConcurrentDictionary<string, FailureWindow> _failures = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, AutoBanRecord> _bans = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    public static string? NormalizeIp(IPAddress? address)
    {
        if (address is null) return null;
        var normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return IPAddress.IsLoopback(normalized) ? null : normalized.ToString();
    }

    public (bool NewlyBanned, int Attempts, DateTimeOffset? ExpiresAtUtc) RecordFailure(
        IPAddress? address,
        int maxAttempts,
        int windowMinutes,
        int banDurationMinutes,
        DateTimeOffset? nowUtc = null)
    {
        var ip = NormalizeIp(address);
        if (ip is null) return (false, 0, null);

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        int threshold = Math.Clamp(maxAttempts, 2, 50);
        var window = TimeSpan.FromMinutes(Math.Clamp(windowMinutes, 1, 60));
        var duration = TimeSpan.FromMinutes(Math.Clamp(banDurationMinutes, 1, 1440));

        lock (_lock)
        {
            PruneExpiredLocked(now);

            if (_bans.TryGetValue(ip, out var existingBan))
            {
                return (false, existingBan.FailedAttempts, existingBan.ExpiresAtUtc);
            }

            var entry = _failures.GetOrAdd(ip, _ => new FailureWindow { Count = 0, WindowStartUtc = now });
            if (now - entry.WindowStartUtc > window)
            {
                entry.Count = 0;
                entry.WindowStartUtc = now;
            }

            entry.Count++;
            int attempts = entry.Count;

            if (attempts >= threshold)
            {
                _failures.TryRemove(ip, out _);
                var expiresAt = now.Add(duration);
                _bans[ip] = new AutoBanRecord(ip, attempts, now, expiresAt);
                return (true, attempts, expiresAt);
            }

            return (false, attempts, null);
        }
    }

    public void RecordSuccess(IPAddress? address)
    {
        var ip = NormalizeIp(address);
        if (ip is null) return;
        lock (_lock)
        {
            _failures.TryRemove(ip, out _);
        }
    }

    public bool IsBanned(IPAddress? address, out AutoBanRecord? ban, DateTimeOffset? nowUtc = null)
    {
        ban = null;
        var ip = NormalizeIp(address);
        if (ip is null) return false;

        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (_bans.TryGetValue(ip, out var existing))
            {
                if (existing.ExpiresAtUtc > now)
                {
                    ban = existing;
                    return true;
                }

                _bans.TryRemove(ip, out _);
            }
            return false;
        }
    }

    public bool Unban(string ipAddress)
    {
        var raw = (ipAddress ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(raw)) return false;

        if (IPAddress.TryParse(raw, out var parsed))
        {
            raw = (parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed).ToString();
        }

        lock (_lock)
        {
            bool removedBan = _bans.TryRemove(raw, out _);
            _failures.TryRemove(raw, out _);
            return removedBan;
        }
    }

    public int UnbanAll()
    {
        lock (_lock)
        {
            int count = _bans.Count;
            _bans.Clear();
            _failures.Clear();
            return count;
        }
    }

    public List<AutoBannedIpDto> GetActiveBans(DateTimeOffset? nowUtc = null)
    {
        var now = nowUtc ?? DateTimeOffset.UtcNow;
        lock (_lock)
        {
            PruneExpiredLocked(now);
            return _bans.Values
                .OrderByDescending(b => b.BannedAtUtc)
                .Select(b =>
                {
                    var rem = b.ExpiresAtUtc - now;
                    string remLabel = rem.TotalHours >= 1
                        ? $"{(int)rem.TotalHours}h {rem.Minutes}m"
                        : rem.TotalMinutes >= 1
                            ? $"{rem.Minutes}m {rem.Seconds}s"
                            : $"{Math.Max(1, rem.Seconds)}s";

                    return new AutoBannedIpDto
                    {
                        IpAddress = b.IpAddress,
                        FailedAttempts = b.FailedAttempts,
                        BannedAtUtc = b.BannedAtUtc,
                        ExpiresAtUtc = b.ExpiresAtUtc,
                        RemainingLabel = remLabel
                    };
                })
                .ToList();
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        foreach (var kv in _bans)
        {
            if (kv.Value.ExpiresAtUtc <= now)
            {
                _bans.TryRemove(kv.Key, out _);
            }
        }
    }
}

/// <summary>
/// Wraps IndependentNTLMAuthenticationProvider to report authentication outcomes
/// without breaking SMBLibrary's SPNEGO/GSSAPI negotiation contract.
/// </summary>
internal sealed class AuditingNtlmMechanism : IGSSMechanism
{
    private readonly IGSSMechanism _inner;
    private readonly Action<object?, string, NTStatus> _onAuthResult;

    public AuditingNtlmMechanism(IGSSMechanism inner, Action<object?, string, NTStatus> onAuthResult)
    {
        _inner = inner;
        _onAuthResult = onAuthResult;
    }

    public byte[] Identifier => _inner.Identifier;

    public NTStatus AcceptSecurityContext(ref object context, byte[] inputToken, out byte[] outputToken)
    {
        NTStatus status = _inner.AcceptSecurityContext(ref context, inputToken, out outputToken);

        if (status != NTStatus.STATUS_MORE_PROCESSING_REQUIRED && status != NTStatus.SEC_I_CONTINUE_NEEDED)
        {
            string userName = ExtractUserName(inputToken);
            _onAuthResult(context, userName, status);
        }

        return status;
    }

    public bool DeleteSecurityContext(ref object context) => _inner.DeleteSecurityContext(ref context);

    public object GetContextAttribute(object context, GSSAttributeName attributeName) =>
        _inner.GetContextAttribute(context, attributeName);

    private static string ExtractUserName(byte[] inputToken)
    {
        try
        {
            if (inputToken is { Length: >= 12 } &&
                AuthenticationMessageUtils.IsSignatureValid(inputToken) &&
                AuthenticationMessageUtils.GetMessageType(inputToken) == MessageTypeName.Authenticate)
            {
                var authMsg = new AuthenticateMessage(inputToken);
                return string.IsNullOrWhiteSpace(authMsg.UserName) ? "(Empty)" : authMsg.UserName.Trim();
            }
        }
        catch
        {
            // Ignore malformed NTLM token parsing
        }

        return "(Unknown)";
    }
}
