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

    /// <summary>A key's history: writes and deletes on a few keys, with versioning switched on (ops 4, 5) and suspended (op 6) along the way.</summary>
    private static readonly Gen<(string Key, int Op)[]> History = Gen.Select(Key, Gen.Int[0, 6]).Array[0, 30];

    private static readonly Gen<((string Key, int Op)[] History, string Prefix, string? Delimiter, int PageSize, bool DeleteAsYouGo)> VersionListing =
        Gen.Select(
            History,
            Gen.OneOfConst("", "a", "a/", "b-"),
            Gen.OneOfConst<string?>(null, "/", "-", "ab"),
            Gen.Int[1, 5],
            Gen.Bool,
            (history, prefix, delimiter, pageSize, deleteAsYouGo) => (history, prefix, delimiter, pageSize, deleteAsYouGo));

    /// <summary>
    /// Paging ListObjectVersions with the key and version id markers yields exactly what a model of S3 versioning yields,
    /// page boundaries inside a key included. It still does when every listed version is deleted before the next page is
    /// asked for, the way a purge walks a bucket, so a marker naming a removed version resumes in the right place.
    /// </summary>
    [Fact]
    public void ListObjectVersions_paging_matches_the_model()
    {
        var multiPage = 0;
        VersionListing.Sample(t =>
        {
            var (bucket, model) = NewVersionedBucket(t.History);
            // Deleting the newer versions makes an older one latest, so IsLatest is compared only when nothing is deleted.
            var expected = VersionModel(model, t.Prefix, t.Delimiter, withLatest: !t.DeleteAsYouGo);
            Assert.Equal(expected, Entries(bucket.ListObjectVersions(new ListVersionsQuery(t.Prefix, t.Delimiter, 1000)), !t.DeleteAsYouGo));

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
            if (pages > 1)
            {
                Interlocked.Increment(ref multiPage);
            }
        }, iter: Iterations);

        Assert.True(multiPage > Iterations / 10, $"only {multiPage} of {Iterations} samples needed more than one page");
    }

    /// <summary>Versions as key@id, markers with !, the newest with *, common prefixes as they are, in listing order.</summary>
    private static List<string> Entries(ListVersionsResult page, bool withLatest)
        => InListingOrder(page.Versions
            .Select(v => Entry(v.Version.Key, v.Version.VersionId ?? "null", v.Version.IsDeleteMarker, withLatest && v.IsLatest))
            .Concat(page.CommonPrefixes));

    private static string Entry(string key, string id, bool marker, bool latest) => $"{key}@{id}{(marker ? "!" : "")}{(latest ? "*" : "")}";

    /// <summary>Stable sort on the key (or common prefix), so each key's versions stay newest first.</summary>
    private static List<string> InListingOrder(IEnumerable<string> entries)
        => entries.OrderBy(e => e.Contains('@') ? e[..e.IndexOf('@')] : e, StringComparer.Ordinal).ToList();

    /// <summary>S3 versioning by the book: each key's versions newest first, then prefix, delimiter and IsLatest as S3 lists them.</summary>
    private static List<string> VersionModel(Dictionary<string, List<(string Id, bool Marker)>> model, string prefix, string? delimiter, bool withLatest)
    {
        var entries = new List<string>();
        foreach (var (key, versions) in model.Where(m => m.Value.Count > 0 && m.Key.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var i = string.IsNullOrEmpty(delimiter) ? -1 : key.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal);
            if (i >= 0)
            {
                var commonPrefix = key[..(i + delimiter!.Length)];
                if (!entries.Contains(commonPrefix))
                {
                    entries.Add(commonPrefix);
                }

                continue;
            }

            entries.AddRange(versions.Select((v, n) => Entry(key, v.Id, v.Marker, withLatest && n == 0)));
        }

        return InListingOrder(entries);
    }

    /// <summary>Replays <paramref name="history"/> on a bucket and on the model; version ids come from one counter, as both hand them out in the same order.</summary>
    private static (Bucket Bucket, Dictionary<string, List<(string Id, bool Marker)>> Model) NewVersionedBucket((string Key, int Op)[] history)
    {
        var next = 0;
        var modelNext = 0;
        var store = new ObjectStore(new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero)), versionIds: () => $"v{++next}");
        store.TryCreateBucket("test", out var bucket);
        var model = new Dictionary<string, List<(string Id, bool Marker)>>(StringComparer.Ordinal);
        var status = BucketVersioning.Unversioned;
        foreach (var (key, op) in history)
        {
            var versions = model.TryGetValue(key, out var list) ? list : model[key] = [];
            switch (op)
            {
                case 0 or 1:
                    bucket.Put(key, new byte[1], ObjectAttributes.Default, ChecksumSet.Empty);
                    if (status == BucketVersioning.Enabled)
                    {
                        versions.Insert(0, ($"v{++modelNext}", false));
                    }
                    else
                    {
                        versions.RemoveAll(v => v.Id == "null");
                        versions.Insert(0, ("null", false));
                    }

                    break;
                case 2 or 3:
                    bucket.Delete(key);
                    versions.RemoveAll(v => status != BucketVersioning.Enabled && v.Id == "null");
                    if (status == BucketVersioning.Enabled)
                    {
                        versions.Insert(0, ($"v{++modelNext}", true));
                    }
                    else if (status == BucketVersioning.Suspended)
                    {
                        versions.Insert(0, ("null", true));
                    }

                    break;
                case 4 or 5:
                    bucket.SetVersioning(status = BucketVersioning.Enabled);
                    break;
                default:
                    bucket.SetVersioning(status = BucketVersioning.Suspended);
                    break;
            }
        }

        return (bucket, model);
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
