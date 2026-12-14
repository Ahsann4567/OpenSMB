using OpenSMB.Core.Models;
using OpenSMB.Core.Security;
using Xunit;

namespace OpenSMB.Tests;

/// <summary>
/// Group permission resolution: effective access is the strongest allow from
/// direct user grants, group grants, and the share's allow-all flags
/// (Windows-style allow union; there are no deny entries).
/// </summary>
public sealed class ShareAccessEvaluatorTests
{
    private static readonly GroupConfig Editors = new()
    {
        Name = "Editors",
        Members = { "alice", "bob" }
    };

    private static readonly GroupConfig Viewers = new()
    {
        Name = "Viewers",
        Members = { "carol" }
    };

    private static ShareConfig CustomShare() => new()
    {
        Name = "Projects",
        AllowAllAuthenticatedRead = false,
        AllowAllAuthenticatedWrite = false
    };

    [Fact]
    public void GroupReadWriteGrant_AppliesToEveryMember()
    {
        var share = CustomShare();
        share.ReadWriteGroups.Add("Editors");

        Assert.Equal(ShareAccessEvaluator.AccessLevel.ReadWrite,
            ShareAccessEvaluator.GetEffectiveAccess(share, "alice", new[] { Editors, Viewers }));
        Assert.True(ShareAccessEvaluator.IsAccessAllowed(share, "bob", new[] { Editors }, needsWrite: true));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "carol", new[] { Editors, Viewers }, needsWrite: false));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "stranger", new[] { Editors }, needsWrite: false));
    }

    [Fact]
    public void GroupReadOnlyGrant_AllowsReadButNotWrite()
    {
        var share = CustomShare();
        share.ReadOnlyGroups.Add("Viewers");

        Assert.Equal(ShareAccessEvaluator.AccessLevel.Read,
            ShareAccessEvaluator.GetEffectiveAccess(share, "carol", new[] { Editors, Viewers }));
        Assert.True(ShareAccessEvaluator.IsAccessAllowed(share, "carol", new[] { Viewers }, needsWrite: false));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "carol", new[] { Viewers }, needsWrite: true));
    }

    [Fact]
    public void DirectAndGroupGrants_CombineAsAllowUnion()
    {
        var share = CustomShare();
        share.ReadOnlyUsers.Add("alice");       // direct Read
        share.ReadWriteGroups.Add("Editors");  // group Read/Write wins
        share.ReadWriteUsers.Add("carol");     // direct Read/Write
        share.ReadOnlyGroups.Add("Viewers");   // group Read must not reduce it

        Assert.Equal(ShareAccessEvaluator.AccessLevel.ReadWrite,
            ShareAccessEvaluator.GetEffectiveAccess(share, "alice", new[] { Editors, Viewers }));
        Assert.Equal(ShareAccessEvaluator.AccessLevel.ReadWrite,
            ShareAccessEvaluator.GetEffectiveAccess(share, "carol", new[] { Editors, Viewers }));
    }

    [Fact]
    public void MultipleGroups_StrongestGrantWins()
    {
        var share = CustomShare();
        share.ReadOnlyGroups.Add("Viewers");
        share.ReadWriteGroups.Add("Editors");

        var bothTeams = new GroupConfig { Name = "Editors", Members = { "dave" } };
        var viewersWithDave = new GroupConfig { Name = "Viewers", Members = { "dave" } };

        Assert.Equal(ShareAccessEvaluator.AccessLevel.ReadWrite,
            ShareAccessEvaluator.GetEffectiveAccess(share, "dave", new[] { viewersWithDave, bothTeams }));
    }

    [Fact]
    public void AllowAllModes_StillApplyAlongsideGroups()
    {
        var share = CustomShare();
        share.AllowAllAuthenticatedRead = true;
        share.ReadWriteGroups.Add("Editors");

        Assert.Equal(ShareAccessEvaluator.AccessLevel.Read,
            ShareAccessEvaluator.GetEffectiveAccess(share, "anyone", new[] { Editors }));
        Assert.Equal(ShareAccessEvaluator.AccessLevel.ReadWrite,
            ShareAccessEvaluator.GetEffectiveAccess(share, "alice", new[] { Editors }));
    }

    [Fact]
    public void Matching_IsCaseInsensitive_AndEmptyUserDenied()
    {
        var share = CustomShare();
        share.ReadWriteGroups.Add("editors");

        Assert.True(ShareAccessEvaluator.IsAccessAllowed(share, "ALICE", new[] { Editors }, needsWrite: true));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "", new[] { Editors }, needsWrite: false));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "  ", new[] { Editors }, needsWrite: false));
    }

    [Fact]
    public void NoGroups_BehavesLikeDirectGrantsOnly()
    {
        var share = CustomShare();
        share.ReadOnlyUsers.Add("viewer");
        share.ReadWriteGroups.Add("Editors");

        Assert.True(ShareAccessEvaluator.IsAccessAllowed(share, "viewer", groups: null, needsWrite: false));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "alice", groups: null, needsWrite: false));
        Assert.False(ShareAccessEvaluator.IsAccessAllowed(share, "alice", Array.Empty<GroupConfig>(), needsWrite: false));
    }
}
