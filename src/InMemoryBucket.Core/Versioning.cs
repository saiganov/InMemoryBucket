using System.Globalization;

namespace InMemoryBucket.Core;

/// <summary>A bucket's versioning state, as PutBucketVersioning sets it and GetBucketVersioning reports it.</summary>
public enum BucketVersioning
{
    /// <summary>Versioning has never been turned on: a write replaces the object, a delete removes it. GetBucketVersioning reports no status.</summary>
    Unversioned,

    /// <summary>Every write adds a version with its own id, and a delete without a version id adds a delete marker.</summary>
    Enabled,

    /// <summary>Writes replace the <c>null</c> version and deletes put a <c>null</c> delete marker; versions with their own ids stay.</summary>
    Suspended,
}

/// <summary>
/// One entry of a key's history: an object, or a delete marker when <see cref="Object"/> is null.
/// A null <see cref="VersionId"/> is the version S3 calls <c>null</c>. <see cref="Sequence"/> grows with every version the
/// bucket stores, so it orders the versions of a key the way S3's time-based ids do, newest highest.
/// </summary>
internal sealed record ObjectVersion(string Key, string? VersionId, DateTimeOffset LastModified, S3Object? Object, long Sequence)
{
    public bool IsDeleteMarker => Object is null;

    /// <summary>Bytes this version holds; a delete marker holds none.</summary>
    public long Size => Object?.Size ?? 0;

    /// <summary>The headers S3 sends with an error about a delete marker: 404 for the current version, 405 for a marker asked by id.</summary>
    public IReadOnlyDictionary<string, string> MarkerHeaders(bool includeLastModified)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["x-amz-delete-marker"] = "true",
            ["x-amz-version-id"] = VersionIds.ToWire(VersionId),
        };
        if (includeLastModified)
        {
            headers["Last-Modified"] = LastModified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
            headers["Allow"] = "DELETE";
        }

        return headers;
    }
}

/// <summary>What DeleteObject did, for its response headers.</summary>
/// <param name="DeleteMarker">A delete marker was created, or the version removed was one.</param>
/// <param name="VersionId">The marker's or the removed version's id; null is the <c>null</c> version.</param>
/// <param name="Versioned">The response carries <c>x-amz-version-id</c>: the bucket is versioned or a version was named.</param>
internal readonly record struct DeleteOutcome(bool DeleteMarker, string? VersionId, bool Versioned);

/// <summary>Version ids on the wire: the <c>null</c> version is spelled <c>"null"</c>.</summary>
internal static class VersionIds
{
    public const string Null = "null";

    /// <summary>32 URL-safe characters, the length S3's own ids have.</summary>
    public static string Random() => Guid.NewGuid().ToString("N");

    public static string ToWire(string? versionId) => versionId ?? Null;

    /// <summary>A version id from a request; <c>"null"</c> becomes null. An empty id is refused, as S3 does.</summary>
    public static string? FromWire(string versionId)
        => versionId.Length == 0
            ? throw new S3Exception(S3ErrorCode.InvalidArgument, "Version id cannot be the empty string")
            : versionId == Null ? null : versionId;
}
