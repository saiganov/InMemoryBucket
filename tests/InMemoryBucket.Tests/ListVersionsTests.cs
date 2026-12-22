using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using InMemoryBucket.AwsSdk;
using Microsoft.Extensions.Time.Testing;

namespace InMemoryBucket.Tests;

/// <summary>
/// ListObjectVersions details the contract suite cannot pin on MinIO: exact LastModified under a fake clock, the next
/// markers, <see cref="InMemoryBucketOptions.ListPageLimit"/>, and the markers the fake refuses.
/// </summary>
public sealed class ListVersionsTests : IDisposable
{
    private const string Bucket = "versions";

    private static readonly DateTimeOffset Start = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeTimeProvider _clock = new(Start);
    private int _nextVersion;
    private InMemoryBucketServer _server = null!;
    private AmazonS3Client _s3 = null!;

    public ListVersionsTests() => Restart(_ => { });

    public void Dispose()
    {
        _s3.Dispose();
        _server.Dispose();
    }

    private void Restart(Action<InMemoryBucketOptions> configure)
    {
        _s3?.Dispose();
        _server?.Dispose();
        _server = new InMemoryBucketServer(o =>
        {
            o.CreateBuckets(Bucket);
            o.TimeProvider = _clock;
            o.VersionIdGenerator = () => $"v{++_nextVersion}";
            configure(o);
        });
        _s3 = _server.CreateClient();
    }

    private Task SetVersioningAsync(VersionStatus status)
        => _s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = status },
        }, Ct);

    private async Task PutAsync(string key, string body)
    {
        await _s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, Ct);
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    private async Task DeleteAsync(string key)
    {
        await _s3.DeleteObjectAsync(Bucket, key, Ct);
        _clock.Advance(TimeSpan.FromMinutes(1));
    }

    private static string Describe(S3ObjectVersion v)
        => $"{v.Key}@{v.VersionId}{(v.IsDeleteMarker == true ? " marker" : "")}{(v.IsLatest == true ? " latest" : "")} {v.LastModified:HH:mm}";

    [Fact]
    public async Task Lists_versions_markers_and_the_null_version_with_their_details()
    {
        await PutAsync("doc", "before versioning");      // 10:00 null
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("doc", "first");                  // 10:01 v1
        await DeleteAsync("doc");                        // 10:02 v2 marker
        await PutAsync("other", "x");                    // 10:03 v3
        await SetVersioningAsync(VersionStatus.Suspended);
        await PutAsync("other", "suspended");            // 10:04 null
        await DeleteAsync("other");                      // 10:05 null marker replaces it

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket }, Ct);

        Assert.Equal(
            [
                "doc@v2 marker latest 10:02",
                "doc@v1 10:01",
                "doc@null 10:00",
                "other@null marker latest 10:05",
                "other@v3 10:03",
            ],
            listed.Versions.Select(Describe));
        Assert.Equal(DateTimeKind.Utc, listed.Versions[0].LastModified!.Value.Kind);
        Assert.False(listed.IsTruncated);
        Assert.Null(listed.NextKeyMarker);
        var v1 = Assert.Single(listed.Versions, v => v.VersionId == "v1");
        Assert.Equal(5, v1.Size);
        Assert.Equal("\"8b04d5e3775d298e78455efc5ca404d5\"", v1.ETag);
    }

    [Fact]
    public async Task Next_markers_name_the_last_entry_of_a_truncated_page()
    {
        await SetVersioningAsync(VersionStatus.Suspended);
        await PutAsync("a", "null");
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("a", "v1");
        await PutAsync("b", "v2");

        var first = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, MaxKeys = 1 }, Ct);
        var second = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, MaxKeys = 1, KeyMarker = "a", VersionIdMarker = "v1" }, Ct);
        var third = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, MaxKeys = 1, KeyMarker = "a", VersionIdMarker = "null" }, Ct);

        Assert.Equal(("a", "v1"), (first.NextKeyMarker, first.NextVersionIdMarker));
        Assert.Equal(("a", "null"), (second.NextKeyMarker, second.NextVersionIdMarker));
        Assert.Equal("a@null", $"{Assert.Single(second.Versions).Key}@{second.Versions[0].VersionId}");
        Assert.Equal("b@v2", $"{Assert.Single(third.Versions).Key}@{third.Versions[0].VersionId}");
        Assert.False(third.IsTruncated);
    }

    [Fact]
    public async Task Key_marker_alone_skips_every_version_of_that_key()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("a", "1");
        await PutAsync("a", "2");
        await PutAsync("b", "3");

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, KeyMarker = "a" }, Ct);

        Assert.Equal(["b@v3"], listed.Versions.Select(v => $"{v.Key}@{v.VersionId}"));
    }

    [Fact]
    public async Task Delimiter_rolls_keys_up_into_common_prefixes()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("dir/a", "1");
        await PutAsync("dir/b", "2");
        await PutAsync("top", "3");

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, Delimiter = "/" }, Ct);

        Assert.Equal(["dir/"], listed.CommonPrefixes);
        Assert.Equal(["top@v3"], listed.Versions.Select(v => $"{v.Key}@{v.VersionId}"));
    }

    [Fact]
    public async Task ListPageLimit_pages_a_small_listing_when_the_caller_passes_no_MaxKeys()
    {
        Restart(o => o.ListPageLimit = 2);
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("purge/doc", "1");
        await PutAsync("purge/doc", "2");
        await DeleteAsync("purge/doc");

        var first = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket }, Ct);
        var capped = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, MaxKeys = 500 }, Ct);
        var second = await _s3.ListVersionsAsync(new ListVersionsRequest
        {
            BucketName = Bucket,
            KeyMarker = first.NextKeyMarker,
            VersionIdMarker = first.NextVersionIdMarker,
        }, Ct);
        var objects = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket }, Ct);
        var objectsV1 = await _s3.ListObjectsAsync(new ListObjectsRequest { BucketName = Bucket }, Ct);
        var uploads = await _s3.ListMultipartUploadsAsync(new ListMultipartUploadsRequest { BucketName = Bucket, MaxUploads = 50 }, Ct);

        Assert.True(first.IsTruncated);
        Assert.Equal(2, first.MaxKeys);
        Assert.Equal(["v3", "v2"], first.Versions.Select(v => v.VersionId));
        Assert.Equal(2, capped.Versions.Count);
        Assert.False(second.IsTruncated);
        Assert.Equal(["v1"], second.Versions.Select(v => v.VersionId));
        Assert.Equal(2, objects.MaxKeys); // the other listings honour the limit too
        Assert.Equal(2, objectsV1.MaxKeys);
        Assert.Equal(2, uploads.MaxUploads);
    }

    [Fact]
    public async Task Default_page_holds_a_thousand_entries()
    {
        Assert.Equal(1000, _server.Options.ListPageLimit);
        await SetVersioningAsync(VersionStatus.Enabled);
        for (var i = 0; i < 3; i++)
        {
            await PutAsync("doc", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket }, Ct);

        Assert.Equal(1000, listed.MaxKeys);
        Assert.Equal(3, listed.Versions.Count);
        Assert.False(listed.IsTruncated);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1001)]
    public void ListPageLimit_outside_1_to_1000_is_refused(int limit)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryBucketOptions().ListPageLimit = limit);

    [Fact]
    public async Task Version_id_marker_without_key_marker_is_refused()
    {
        var error = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, VersionIdMarker = "v1" }, Ct));

        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal("InvalidArgument", error.ErrorCode);
    }

    [Fact]
    public async Task Version_id_marker_the_key_does_not_know_goes_on_with_the_next_key()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("doc", "1");
        await PutAsync("next", "2");

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, KeyMarker = "doc", VersionIdMarker = "never" }, Ct);

        Assert.Equal(["next@v2"], listed.Versions.Select(v => $"{v.Key}@{v.VersionId}"));
    }

    [Fact]
    public async Task Removed_versions_are_forgotten_once_their_key_has_no_versions_left()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("doc", "1");
        await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = "doc", VersionId = "v1" }, Ct);
        await PutAsync("doc", "2"); // the key starts over: v1 is unknown again

        var listed = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket, KeyMarker = "doc", VersionIdMarker = "v1" }, Ct);

        Assert.Empty(listed.Versions ?? []); // v2 is newer than the marker, as a version written after it is on S3
    }

    [Fact]
    public async Task A_marker_deleted_since_the_last_page_still_resumes_after_it()
    {
        Restart(o => o.ListPageLimit = 2);
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutAsync("doc", "1");
        await PutAsync("doc", "2");
        await PutAsync("doc", "3");

        var first = await _s3.ListVersionsAsync(new ListVersionsRequest { BucketName = Bucket }, Ct);
        foreach (var version in first.Versions)
        {
            await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = version.Key, VersionId = version.VersionId }, Ct);
        }

        var second = await _s3.ListVersionsAsync(new ListVersionsRequest
        {
            BucketName = Bucket,
            KeyMarker = first.NextKeyMarker,
            VersionIdMarker = first.NextVersionIdMarker,
        }, Ct);

        Assert.Equal(["v3", "v2"], first.Versions.Select(v => v.VersionId));
        Assert.Equal(["v1"], second.Versions.Select(v => v.VersionId));
        Assert.True(second.Versions[0].IsLatest); // v1 is the only version left
    }
}
