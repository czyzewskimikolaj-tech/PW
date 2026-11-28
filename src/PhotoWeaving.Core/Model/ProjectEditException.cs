namespace PhotoWeaving.Core.Model;

/// <summary>Why a set edit or a canvas change was rejected; the UI words it from this code.</summary>
public enum ProjectEditError
{
    /// <summary>A set would have more than <see cref="Geometry.StripLimits.MaxStripsPerSet"/> strips.</summary>
    StripLimit,
    /// <summary>The centreline table of a sine or guide set would exceed <see cref="Geometry.GuideTable.MaxAllowedErrorPx"/>.</summary>
    TableError,
}

/// <summary>Rejected edit with its reason and the sets it concerns. <see cref="Exception.Message"/> is English, for logs.</summary>
public sealed class ProjectEditException : InvalidOperationException
{
    public ProjectEditException(ProjectEditError error, IReadOnlyList<StripSetId> sets, string message) : base(message)
    {
        Error = error;
        Sets = sets;
    }

    public ProjectEditError Error { get; }

    /// <summary>Sets that would break the limit, in list order.</summary>
    public IReadOnlyList<StripSetId> Sets { get; }
}
