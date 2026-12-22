using InMemoryBucket.Core;
using CsCheck;
using Microsoft.Extensions.Time.Testing;

namespace InMemoryBucket.Tests;

/// <summary>
/// Paging through a listing with any prefix, delimiter and page size must yield exactly what a one-shot LINQ model yields:
/// every key or common prefix once, in S3 order, and the walk must end. Keys use a tiny alphabet so they share prefixes often.
/// </summary>
public class ListingPropertyTests
{
    private const int Iterations = 2_000;

    private static readonly Gen<string> Key = Gen.String[Gen.Char["ab/-"], 1, 5];

    private static readonly Gen<(string[] Keys, string Prefix, string? Delimiter, int PageSize)> Listing =
        Gen.Select(
            Key.Array[0, 12],
            Gen.OneOfConst("", "a", "a/", "b-"),
            Gen.OneOfConst<string?>(null, "/", "-", "ab"),
            Gen.Int[1, 5],
            (keys, prefix, delimiter, pageSize) => (keys.Distinct(StringComparer.Ordinal).ToArray(), prefix, delimiter, pageSize));

    [Fact]
    public void ListObjectsV2_paging_matches_the_model()
    {
        Listing.Sample(t =>
        {
            var bucket = NewBucket(t.Keys);
            var walked = new List<string>();
            string? token = null;
            var pages = 0;
            ListObjectsV2Result page;
            do
            {
                page = bucket.ListObjectsV2(new ListObjectsV2Query(t.Prefix, t.Delimiter, t.PageSize, ContinuationToken: token));
                Assert.True(page.KeyCount <= t.PageSize);
                Assert.Equal(page.KeyCount, page.Contents.Count + page.CommonPrefixes.Count);
                walked.AddRange(Merge(page.Contents.Select(o => o.Key), page.CommonPrefixes));
                token = page.NextContinuationToken;
                Assert.True(++pages <= t.Keys.Length + 1, "listing did not terminate");
            }
            while (page.IsTruncated);

            Assert.Equal(Model(t.Keys, t.Prefix, t.Delimiter), walked);
        }, iter: Iterations);
    }

    [Fact]
    public void ListMultipartUploads_paging_matches_the_model()
    {
        Listing.Sample(t =>
        {
            var bucket = NewBucket();
            foreach (var key in t.Keys)
            {
                bucket.CreateMultipartUpload(key, ObjectAttributes.Default, null, null);
            }

            var walked = new List<string>();
            string? keyMarker = null;
            string? uploadIdMarker = null;
            var pages = 0;
            ListMultipartUploadsResult page;
            do
            {
                page = bucket.ListMultipartUploads(new ListMultipartUploadsQuery(t.Prefix, t.Delimiter, t.PageSize, keyMarker, uploadIdMarker));
                Assert.True(page.Uploads.Count + page.CommonPrefixes.Count <= t.PageSize);
                walked.AddRange(Merge(page.Uploads.Select(u => u.Key), page.CommonPrefixes));
                keyMarker = page.NextKeyMarker;
                uploadIdMarker = page.NextUploadIdMarker;
                Assert.True(++pages <= t.Keys.Length + 1, "listing did not terminate");
            }
            while (page.IsTruncated);

            Assert.Equal(Model(t.Keys, t.Prefix, t.Delimiter), walked);
        }, iter: Iterations);
    }

    /// <summary>A key's history: writes and deletes on a few keys, with versioning switched on and suspended along the way.</summary>
    private static readonly Gen<(string Key, int Op)[]> History = Gen.Select(Key, Gen.Int[0, 5]).Array[0, 20];

    private static readonly Gen<((string Key, int Op)[] History, string Prefix, string? Delimiter, int PageSize, bool DeleteAsYouGo)> VersionListing =
        Gen.Select(
            History,
            Gen.OneOfConst("", "a", "a/", "b-"),
            Gen.OneOfConst<string?>(null, "/", "-", "ab"),
            Gen.Int[1, 5],
            Gen.Bool,
            (history, prefix, delimiter, pageSize, deleteAsYouGo) => (history, prefix, delimiter, pageSize, deleteAsYouGo));

    /// <summary>
    /// Paging ListObjectVersions with the key and version id markers yields exactly the one-page listing, page boundaries
    /// inside a key included. It still does when every listed version is deleted before the next page is asked for, the
    /// way a purge walks a bucket, so a marker naming a removed version resumes in the right place.
    /// </summary>
    [Fact]
    public void ListObjectVersions_paging_matches_the_one_page_listing()
    {
        VersionListing.Sample(t =>
        {
            var bucket = NewVersionedBucket(t.History);
            // Deleting the newer versions makes an older one latest, so IsLatest is compared only when nothing is deleted.
            var expected = Entries(bucket.ListObjectVersions(new ListVersionsQuery(t.Prefix, t.Delimiter, 1000)), !t.DeleteAsYouGo);

            var walked = new List<string>();
            string? keyMarker = null;
            string? versionIdMarker = null;
            var pages = 0;
            ListVersionsResult page;
            do
            {
                page = bucket.ListObjectVersions(new ListVersionsQuery(t.Prefix, t.Delimiter, t.PageSize, keyMarker, versionIdMarker));
                Assert.True(page.Versions.Count + page.CommonPrefixes.Count <= t.PageSize);
                walked.AddRange(Entries(page, !t.DeleteAsYouGo));
                if (t.DeleteAsYouGo)
                {
                    foreach (var (version, _) in page.Versions)
                    {
                        bucket.Delete(version.Key, version.VersionId ?? "null");
                    }
                }

                keyMarker = page.NextKeyMarker;
                versionIdMarker = page.NextVersionIdMarker;
                Assert.True(++pages <= expected.Count + 1, "listing did not terminate");
            }
            while (page.IsTruncated);

            Assert.Equal(expected, walked);
        }, iter: Iterations);
    }

    /// <summary>Versions as key@id (latest marked), markers as key@id!, common prefixes as they are, in listing order.</summary>
    private static List<string> Entries(ListVersionsResult page, bool withLatest)
        => page.Versions
            .Select(v => $"{v.Version.Key}@{v.Version.VersionId ?? "null"}{(v.Version.IsDeleteMarker ? "!" : "")}{(withLatest && v.IsLatest ? "*" : "")}")
            .Concat(page.CommonPrefixes)
            .OrderBy(e => e.Contains('@') ? e[..e.IndexOf('@')] : e, StringComparer.Ordinal) // stable: keeps each key's versions newest first
            .ToList();

    private static Bucket NewVersionedBucket((string Key, int Op)[] history)
    {
        var next = 0;
        var store = new ObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)), versionIds: () => $"v{++next}");
        store.TryCreateBucket("test", out var bucket);
        foreach (var (key, op) in history)
        {
            switch (op)
            {
                case 0 or 1:
                    bucket.Put(key, new byte[1], ObjectAttributes.Default, ChecksumSet.Empty);
                    break;
                case 2 or 3:
                    bucket.Delete(key);
                    break;
                case 4:
                    bucket.SetVersioning(BucketVersioning.Enabled);
                    break;
                default:
                    bucket.SetVersioning(BucketVersioning.Suspended);
                    break;
            }
        }

        return bucket;
    }

    /// <summary>
    /// S3 semantics in one pass: keys under the prefix in byte order, each rolled up to prefix + text + delimiter when the
    /// delimiter occurs after the prefix, duplicates of a common prefix dropped. A common prefix's keys are contiguous in
    /// that order, so first occurrence is also its listing position.
    /// </summary>
    private static List<string> Model(string[] keys, string prefix, string? delimiter)
        => keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(k => k, StringComparer.Ordinal)
            .Select(k =>
            {
                if (string.IsNullOrEmpty(delimiter))
                {
                    return k;
                }

                var i = k.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
                return i < 0 ? k : k[..(i + delimiter.Length)];
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>A page reports keys and common prefixes separately; S3 order interleaves them.</summary>
    private static IEnumerable<string> Merge(IEnumerable<string> keys, IEnumerable<string> prefixes)
        => keys.Concat(prefixes).OrderBy(k => k, StringComparer.Ordinal);

    private static Bucket NewBucket(params string[] keys)
    {
        var store = new ObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 11, 9, 10, 0, 0, TimeSpan.Zero)));
        store.TryCreateBucket("test", out var bucket);
        foreach (var key in keys)
        {
            bucket.Put(key, new byte[1], ObjectAttributes.Default, ChecksumSet.Empty);
        }

        return bucket;
    }
}
