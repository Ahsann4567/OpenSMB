using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OpenSMB.Core.Models;
using SMBLibrary;
using SMBLibrary.Authentication.GSSAPI;
using SMBLibrary.Authentication.NTLM;
using SMBLibrary.Win32.Security;

namespace OpenSMB.Service.Engine;

[SupportedOSPlatform("windows")]
public static class WindowsAccountEnumerator
{
    private static readonly HashSet<string> BuiltInSystemAccounts = new(StringComparer.OrdinalIgnoreCase)
    {
        "Guest",
        "DefaultAccount",
        "WDAGUtilityAccount",
        "krbtgt"
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_10
    {
        public string usri10_name;
        public string usri10_comment;
        public string usri10_usr_comment;
        public string usri10_full_name;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint NetUserGetInfo(
        string? servername,
        string username,
        uint level,
        out IntPtr bufptr);

    public static List<WindowsAccountDto> GetEnabledLocalAccounts()
    {
        var results = new List<WindowsAccountDto>();
        List<string> usernames;
        try
        {
            usernames = NetworkAPI.EnumerateEnabledUsers() ?? new List<string>();
        }
        catch
        {
            return results;
        }

        foreach (var raw in usernames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var name = (raw ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(name) || name.EndsWith("$", StringComparison.Ordinal) || BuiltInSystemAccounts.Contains(name))
            {
                continue;
            }

            bool emptyPwd = false;
            try
            {
                emptyPwd = LoginAPI.HasEmptyPassword(name);
            }
            catch
            {
                emptyPwd = false;
            }

            results.Add(new WindowsAccountDto
            {
                Username = name,
                FullName = TryGetFullName(name),
                HasEmptyPassword = emptyPwd
            });
        }

        return results
            .OrderBy(u => u.HasEmptyPassword)
            .ThenBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string TryGetFullName(string username)
    {
        IntPtr buf = IntPtr.Zero;
        try
        {
            if (NetUserGetInfo(null, username, 10, out buf) == 0 && buf != IntPtr.Zero)
            {
                var info = Marshal.PtrToStructure<USER_INFO_10>(buf);
                return (info.usri10_full_name ?? string.Empty).Trim();
            }
        }
        catch
        {
            // Ignore optional FullName lookup errors
        }
        finally
        {
            if (buf != IntPtr.Zero)
            {
                try { NetworkAPI.NetApiBufferFree(buf); } catch { }
            }
        }

        return string.Empty;
    }
}

/// <summary>
/// Routes NTLM authentication either to Windows SSPI (for selectively imported Windows accounts)
/// or to IndependentNTLMAuthenticationProvider (for OpenSMB-managed accounts) on the same SMB server.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HybridNtlmMechanism : IGSSMechanism
{
    private sealed class HybridAuthContext
    {
        public object? SspiContext;
        public object? IndependentContext;
        public byte[]? ServerChallenge;
        public bool SspiUnavailable;
        public IGSSMechanism? ActiveMechanism;
        public object? ActiveContext;
    }

    private readonly IntegratedNTLMAuthenticationProvider _integrated = new();
    private readonly IndependentNTLMAuthenticationProvider _independent;
    private readonly Func<string, (bool Found, bool IsEnabled, bool UseWindowsAuth)> _lookupUser;

    public HybridNtlmMechanism(
        GetUserPassword getUserPassword,
        Func<string, (bool Found, bool IsEnabled, bool UseWindowsAuth)> lookupUser)
    {
        _independent = new IndependentNTLMAuthenticationProvider(
            getUserPassword,
            maxLoginAttemptsInWindow: 1000,
            loginWindowDuration: TimeSpan.FromMinutes(5));
        _lookupUser = lookupUser;
    }

    public byte[] Identifier => _independent.Identifier;

    public NTStatus AcceptSecurityContext(ref object context, byte[] inputToken, out byte[] outputToken)
    {
        if (context is null || IsNegotiateMessage(inputToken))
        {
            var hybrid = new HybridAuthContext();
            object? sspiCtx = null;
            NTStatus status;
            try
            {
                status = _integrated.AcceptSecurityContext(ref sspiCtx!, inputToken, out outputToken);
            }
            catch
            {
                status = NTStatus.STATUS_LOGON_FAILURE;
                outputToken = Array.Empty<byte>();
            }

            if ((status == NTStatus.STATUS_MORE_PROCESSING_REQUIRED || status == NTStatus.SEC_I_CONTINUE_NEEDED) &&
                TryExtractChallenge(outputToken, out var serverChallenge))
            {
                hybrid.SspiContext = sspiCtx;
                hybrid.ServerChallenge = serverChallenge;
                context = hybrid;
                return NTStatus.STATUS_MORE_PROCESSING_REQUIRED;
            }

            if (sspiCtx is not null)
            {
                try { _integrated.DeleteSecurityContext(ref sspiCtx!); } catch { }
            }

            // Fallback to pure user-space NTLM if SSPI cannot initiate negotiation
            object? indCtx = null;
            status = _independent.AcceptSecurityContext(ref indCtx!, inputToken, out outputToken);
            hybrid.IndependentContext = indCtx;
            hybrid.SspiUnavailable = true;
            hybrid.ActiveMechanism = _independent;
            hybrid.ActiveContext = indCtx;
            context = hybrid;
            return status;
        }

        if (context is not HybridAuthContext state)
        {
            outputToken = Array.Empty<byte>();
            return NTStatus.STATUS_INVALID_HANDLE;
        }

        var userName = ExtractUserName(inputToken);
        var (found, isEnabled, useWindowsAuth) = _lookupUser(userName);
        if (!found || !isEnabled)
        {
            CleanupSspi(state);
            outputToken = Array.Empty<byte>();
            return NTStatus.STATUS_LOGON_FAILURE;
        }

        if (useWindowsAuth)
        {
            if (state.SspiUnavailable || state.SspiContext is null)
            {
                outputToken = Array.Empty<byte>();
                return NTStatus.STATUS_LOGON_FAILURE;
            }

            var sspiCtx = state.SspiContext;
            var status = _integrated.AcceptSecurityContext(ref sspiCtx!, inputToken, out outputToken);
            state.SspiContext = sspiCtx;
            state.ActiveMechanism = _integrated;
            state.ActiveContext = sspiCtx;

            if (status == NTStatus.STATUS_SUCCESS && (IsTrueAttribute(_integrated, sspiCtx, GSSAttributeName.IsGuest) ||
                                                      IsTrueAttribute(_integrated, sspiCtx, GSSAttributeName.IsAnonymous)))
            {
                CleanupSspi(state);
                outputToken = Array.Empty<byte>();
                return NTStatus.STATUS_LOGON_FAILURE;
            }

            return status;
        }

        // OpenSMB custom account path: release unused SSPI context and verify against the challenge sent in step 1
        CleanupSspi(state);
        object? customCtx = state.IndependentContext
            ?? (state.ServerChallenge is not null
                ? new IndependentNTLMAuthenticationProvider.AuthContext(state.ServerChallenge)
                : null);

        if (customCtx is null)
        {
            outputToken = Array.Empty<byte>();
            return NTStatus.STATUS_INVALID_HANDLE;
        }

        var customStatus = _independent.AcceptSecurityContext(ref customCtx!, inputToken, out outputToken);
        state.IndependentContext = customCtx;
        state.ActiveMechanism = _independent;
        state.ActiveContext = customCtx;
        return customStatus;
    }

    public bool DeleteSecurityContext(ref object context)
    {
        if (context is not HybridAuthContext state)
        {
            context = null!;
            return true;
        }

        bool ok = true;
        if (state.SspiContext is not null)
        {
            try
            {
                var ctx = state.SspiContext;
                ok &= _integrated.DeleteSecurityContext(ref ctx!);
            }
            catch { }
            state.SspiContext = null;
        }

        if (state.IndependentContext is not null)
        {
            try
            {
                var ctx = state.IndependentContext;
                ok &= _independent.DeleteSecurityContext(ref ctx!);
            }
            catch { }
            state.IndependentContext = null;
        }

        state.ActiveContext = null;
        state.ActiveMechanism = null;
        context = null!;
        return ok;
    }

    public object GetContextAttribute(object context, GSSAttributeName attributeName)
    {
        if (context is HybridAuthContext { ActiveMechanism: not null, ActiveContext: not null } state)
        {
            return state.ActiveMechanism.GetContextAttribute(state.ActiveContext, attributeName);
        }

        return null!;
    }

    private void CleanupSspi(HybridAuthContext state)
    {
        if (state.SspiContext is not null)
        {
            try
            {
                var ctx = state.SspiContext;
                _integrated.DeleteSecurityContext(ref ctx!);
            }
            catch { }
            state.SspiContext = null;
        }
    }

    private static bool IsNegotiateMessage(byte[] token)
    {
        try
        {
            return token is { Length: >= 12 } &&
                   AuthenticationMessageUtils.IsSignatureValid(token) &&
                   AuthenticationMessageUtils.GetMessageType(token) == MessageTypeName.Negotiate;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtractChallenge(byte[] token, out byte[] serverChallenge)
    {
        serverChallenge = Array.Empty<byte>();
        try
        {
            if (token is { Length: >= 32 } &&
                AuthenticationMessageUtils.IsSignatureValid(token) &&
                AuthenticationMessageUtils.GetMessageType(token) == MessageTypeName.Challenge)
            {
                var msg = new ChallengeMessage(token);
                if (msg.ServerChallenge is { Length: 8 })
                {
                    serverChallenge = msg.ServerChallenge;
                    return true;
                }
            }
        }
        catch
        {
            // Ignore malformed challenge packet
        }

        return false;
    }

    private static string ExtractUserName(byte[] inputToken)
    {
        try
        {
            if (inputToken is { Length: >= 12 } &&
                AuthenticationMessageUtils.IsSignatureValid(inputToken) &&
                AuthenticationMessageUtils.GetMessageType(inputToken) == MessageTypeName.Authenticate)
            {
                var authMsg = new AuthenticateMessage(inputToken);
                return (authMsg.UserName ?? string.Empty).Trim();
            }
        }
        catch
        {
            // Ignore malformed NTLM authenticate packet
        }

        return string.Empty;
    }

    private static bool IsTrueAttribute(IGSSMechanism mech, object ctx, GSSAttributeName attr)
    {
        try
        {
            return mech.GetContextAttribute(ctx, attr) is bool b && b;
        }
        catch
        {
            return false;
        }
    }
}
