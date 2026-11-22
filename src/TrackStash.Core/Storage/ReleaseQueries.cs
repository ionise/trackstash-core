namespace TrackStash.Core.Storage;

public sealed record ReleaseQuery(int Page = 1, int PageSize = 25, string? Search = null, string? LabelId = null,
    string? Media = null, string? Sort = null, bool Descending = false)
{
    public void Validate()
    {
        if (Page < 1 || PageSize is < 1 or > 100 || Search?.Length > 200 || LabelId?.Length > 200 ||
            LabelId is not null && string.IsNullOrWhiteSpace(LabelId))
            throw new ReleaseQueryValidationException("Use page >=1, pageSize 1-100, search up to 200 characters and a nonempty label ID.");
        if (Media is not (null or "none" or "partial" or "complete" or "no-tracks"))
            throw new ReleaseQueryValidationException("Release media filter must be none, partial, complete or no-tracks.");
        if (Sort is not (null or "title" or "date" or "catalog" or "missing"))
            throw new ReleaseQueryValidationException("Release sort must be title, date, catalog or missing.");
    }
}
public sealed record CatalogReleaseSummary(string Id, string? Title, string? CatalogNumber, string? PublishDate,
    string? LabelId, string? LabelName, int PlacementCount, int CoveredPlacementCount = 0);
public sealed record CatalogReleasePage(IReadOnlyList<CatalogReleaseSummary> Items, int Total, int Page, int PageSize);
public sealed class ReleaseQueryValidationException(string message) : Exception(message);
