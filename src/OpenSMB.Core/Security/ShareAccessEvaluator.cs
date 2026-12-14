using OpenSMB.Core.Models;

namespace OpenSMB.Core.Security;

/// <summary>
/// Resolves a user's effective access to a share, combining direct per-user
/// permissions with permissions granted to groups the user belongs to.
///
/// Resolution rule (Windows-style allow union): OpenSMB has no deny entries,
/// so effective access is the strongest allow granted by any source — the
/// share's allow-all-authenticated flags, a direct user entry, or any group
/// the user is a member of. Read &amp; Write implies Read. A group grant never
/// reduces access a user already has directly, and a direct grant never
/// reduces access inherited from a group.
/// </summary>
public static class ShareAccessEvaluator
{
    public enum AccessLevel
    {
        None = 0,
        Read = 1,
        ReadWrite = 2
    }

    public static AccessLevel GetEffectiveAccess(
        ShareConfig share,
        string userName,
        IEnumerable<GroupConfig>? groups)
    {
        if (share is null || string.IsNullOrWhiteSpace(userName))
        {
            return AccessLevel.None;
        }

        var user = userName.Trim();

        var level = AccessLevel.None;
        if (share.AllowAllAuthenticatedWrite)
        {
            level = AccessLevel.ReadWrite;
        }
        else if (share.AllowAllAuthenticatedRead)
        {
            level = AccessLevel.Read;
        }

        if (ContainsName(share.ReadWriteUsers, user))
        {
            level = AccessLevel.ReadWrite;
        }
        else if (level == AccessLevel.None && ContainsName(share.ReadOnlyUsers, user))
        {
            level = AccessLevel.Read;
        }

        if (level != AccessLevel.ReadWrite && groups is not null)
        {
            foreach (var group in groups)
            {
                if (group is null || string.IsNullOrWhiteSpace(group.Name))
                {
                    continue;
                }

                if (!ContainsName(group.Members, user))
                {
                    continue;
                }

                if (ContainsName(share.ReadWriteGroups, group.Name.Trim()))
                {
                    return AccessLevel.ReadWrite;
                }

                if (level == AccessLevel.None && ContainsName(share.ReadOnlyGroups, group.Name.Trim()))
                {
                    level = AccessLevel.Read;
                }
            }
        }

        return level;
    }

    public static bool IsAccessAllowed(
        ShareConfig share,
        string userName,
        IEnumerable<GroupConfig>? groups,
        bool needsWrite)
    {
        var level = GetEffectiveAccess(share, userName, groups);
        return needsWrite
            ? level == AccessLevel.ReadWrite
            : level >= AccessLevel.Read;
    }

    private static bool ContainsName(IEnumerable<string>? names, string value) =>
        names is not null &&
        names.Any(n => string.Equals(n?.Trim(), value, StringComparison.OrdinalIgnoreCase));
}
