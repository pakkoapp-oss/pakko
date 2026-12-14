using Archiver.Core.Models;

namespace Archiver.App.Core;

/// <summary>
/// T-F603: the "New archive" card's option to test each archive before it is kept. Off until
/// ticked; under the TestCreatedArchives policy ticked and fixed.
/// </summary>
public static class TestArchiveOption
{
    /// <summary>Whether the box starts ticked.</summary>
    public static bool InitiallyChecked(GroupPolicyOptions policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return policy.TestCreatedArchives;
    }

    /// <summary>Whether the user may change the box.</summary>
    public static bool CanChange(GroupPolicyOptions policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return !policy.TestCreatedArchives;
    }

    /// <summary>What <see cref="ArchiveOptions.TestArchive"/> gets.</summary>
    public static bool Requested(GroupPolicyOptions policy, bool userChecked)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return userChecked || policy.TestCreatedArchives;
    }
}
