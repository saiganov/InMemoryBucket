using System.Text;

namespace InMemoryBucket.Core;

internal sealed record ListObjectsV2Query(
    string Prefix = "",
    string? Delimiter = null,
    int MaxKeys = 1000,
    string? ContinuationToken = null,
    string? StartAfter = null);

internal sealed record ListObjectsV2Result(
    IReadOnlyList<S3Object> Contents,
    IReadOnlyList<string> CommonPrefixes,
    bool IsTruncated,
    string? NextContinuationToken,
    int KeyCount);

internal sealed record ListVersionsQuery(
    string Prefix = "",
    string? Delimiter = null,
    int MaxKeys = 1000,
    string? KeyMarker = null,
    string? VersionIdMarker = null);

/// <summary>One entry of a ListObjectVersions page: a version or a delete marker, and whether it is the key's newest.</summary>
internal readonly record struct ListedVersion(ObjectVersion Version, bool IsLatest);

/// <summary>A ListObjectVersions page. The next markers are set only when the page is truncated; <see cref="NextVersionIdMarker"/> is in wire form (<c>"null"</c>).</summary>
internal sealed record ListVersionsResult(
    IReadOnlyList<ListedVersion> Versions,
    IReadOnlyList<string> CommonPrefixes,
    bool IsTruncated,
    string? NextKeyMarker,
    string? NextVersionIdMarker);

internal static class ContinuationTokens
{
    public static string Encode(string lastKey) => Convert.ToBase64String(Encoding.UTF8.GetBytes(lastKey));

    public static string Decode(string token)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(token));
        }
        catch (FormatException)
        {
            throw new S3Exception(S3ErrorCode.InvalidArgument, "The continuation token provided is incorrect");
        }
    }
}
