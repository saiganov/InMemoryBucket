using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace InMemoryBucket.ContractTests;

/// <summary>
/// Versioning: bucket state, versions of one key, delete markers and the <c>null</c> version across Enabled and Suspended.
/// Listing versions is not covered here. Without it a bucket with old versions cannot be emptied by listing, so every
/// version a test creates is recorded and deleted by id before the bucket goes.
/// </summary>
public abstract partial class S3ContractTests
{
    private readonly List<(string Key, string VersionId)> _trackedVersions = [];

    private async Task SetVersioningAsync(VersionStatus status)
        => await S3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = status },
        }, Ct);

    private async Task<VersionStatus> VersioningAsync()
        => (await S3.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = Bucket }, Ct)).VersioningConfig.Status;

    /// <summary>Writes <paramref name="body"/> and returns the version id S3 reports, <c>"null"</c> included; tracked for cleanup.</summary>
    private async Task<string?> PutVersionAsync(string key, string body)
    {
        var response = await S3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, Ct);
        Track(key, string.IsNullOrEmpty(response.VersionId) ? "null" : response.VersionId);
        return response.VersionId;
    }

    /// <summary>The <c>null</c> version id, which MinIO leaves out of its responses (see <see cref="S3Backend.ReportsNullVersionId"/>).</summary>
    private void AssertNullVersionId(string? actual)
    {
        if (Backend.ReportsNullVersionId)
        {
            Assert.Equal("null", actual);
        }
        else
        {
            Assert.True(string.IsNullOrEmpty(actual) || actual == "null", $"Expected the null version, got '{actual}'.");
        }
    }

    private async Task<DeleteObjectResponse> DeleteAsync(string key, string? versionId = null)
    {
        var response = await S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key, VersionId = versionId }, Ct);
        Track(key, response.DeleteMarker == "true" && string.IsNullOrEmpty(response.VersionId) ? "null" : response.VersionId);
        return response;
    }

    private void Track(string key, string? versionId)
    {
        if (!string.IsNullOrEmpty(versionId))
        {
            lock (_trackedVersions)
            {
                _trackedVersions.Add((key, versionId));
            }
        }
    }

    private async Task<string> ReadVersionAsync(string key, string versionId)
    {
        using var response = await S3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = key, VersionId = versionId }, Ct);
        if (versionId == "null")
        {
            AssertNullVersionId(response.VersionId);
        }
        else
        {
            Assert.Equal(versionId, response.VersionId);
        }

        using var reader = new StreamReader(response.ResponseStream);
        return await reader.ReadToEndAsync(Ct);
    }

    private async Task DeleteTrackedVersionsAsync()
    {
        foreach (var (key, versionId) in _trackedVersions.Distinct())
        {
            try
            {
                await S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key, VersionId = versionId }, CancellationToken.None);
            }
            catch (AmazonS3Exception e) when (e.ErrorCode == "NoSuchBucket")
            {
                return;
            }
        }
    }

    /// <summary>What ListObjectVersions still shows, for a cleanup failure message.</summary>
    private async Task<string> DescribeVersionsAsync(string bucket)
    {
        try
        {
            var listed = await S3.ListVersionsAsync(new ListVersionsRequest { BucketName = bucket }, CancellationToken.None);
            return string.Join(", ", (listed.Versions ?? []).Select(v => $"{v.Key}@{v.VersionId}{(v.IsDeleteMarker == true ? " (marker)" : "")}"));
        }
        catch (AmazonS3Exception e)
        {
            return $"(cannot list versions: {e.ErrorCode})";
        }
    }

    /// <summary>
    /// Deletes every version and delete marker through ListObjectVersions where the backend has it (MinIO). The fake
    /// answers 501 until it does, and the tests delete what they created by id instead.
    /// </summary>
    private async Task DeleteListedVersionsAsync(string bucket)
    {
        var request = new ListVersionsRequest { BucketName = bucket };
        ListVersionsResponse page;
        do
        {
            try
            {
                page = await S3.ListVersionsAsync(request, CancellationToken.None);
            }
            catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotImplemented)
            {
                return;
            }

            foreach (var version in page.Versions ?? [])
            {
                await S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = version.Key, VersionId = version.VersionId }, CancellationToken.None);
            }

            request.KeyMarker = page.NextKeyMarker;
            request.VersionIdMarker = page.NextVersionIdMarker;
        }
        while (page.IsTruncated == true);
    }

    // ------------------------------------------------------------- versioning

    [Fact]
    public async Task Versioning_can_be_enabled_suspended_and_enabled_again()
    {
        Assert.Equal(VersionStatus.Off, await VersioningAsync());

        await SetVersioningAsync(VersionStatus.Enabled);
        Assert.Equal(VersionStatus.Enabled, await VersioningAsync());

        await SetVersioningAsync(VersionStatus.Suspended);
        Assert.Equal(VersionStatus.Suspended, await VersioningAsync());

        await SetVersioningAsync(VersionStatus.Enabled);
        Assert.Equal(VersionStatus.Enabled, await VersioningAsync());
    }

    [Fact]
    public async Task Unversioned_bucket_overwrites_and_deletes_without_versions()
    {
        Assert.True(string.IsNullOrEmpty(await PutVersionAsync("plain", "one")));
        Assert.True(string.IsNullOrEmpty(await PutVersionAsync("plain", "two")));
        Assert.Equal("two", await ReadAsync("plain"));

        var deleted = await DeleteAsync("plain");

        Assert.True(string.IsNullOrEmpty(deleted.DeleteMarker));
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("plain"));
        Assert.Equal("NoSuchKey", error.ErrorCode);
        await S3.DeleteBucketAsync(Bucket, Ct); // nothing left behind: no versions, no markers
    }

    [Fact]
    public async Task Enabled_bucket_keeps_every_write_as_a_version()
    {
        var before = await PutVersionAsync("doc", "before versioning");
        Assert.True(string.IsNullOrEmpty(before));
        await SetVersioningAsync(VersionStatus.Enabled);

        var v1 = await PutVersionAsync("doc", "first");
        var v2 = await PutVersionAsync("doc", "second");

        Assert.False(string.IsNullOrEmpty(v1));
        Assert.False(string.IsNullOrEmpty(v2));
        Assert.NotEqual(v1, v2);
        Assert.NotEqual("null", v1);

        using (var current = await S3.GetObjectAsync(Bucket, "doc", Ct))
        {
            Assert.Equal(v2, current.VersionId);
        }

        Assert.Equal("second", await ReadAsync("doc"));
        Assert.Equal("first", await ReadVersionAsync("doc", v1!));
        Assert.Equal("second", await ReadVersionAsync("doc", v2!));
        Assert.Equal("before versioning", await ReadVersionAsync("doc", "null"));

        var head = await S3.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = Bucket, Key = "doc", VersionId = v1 }, Ct);
        Assert.Equal(v1, head.VersionId);
        Assert.Equal(5, head.ContentLength);
    }

    [Fact]
    public async Task Delete_without_version_id_adds_a_delete_marker()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutVersionAsync("gone", "kept as a version");
        await PutVersionAsync("neighbour", "untouched");

        var deleted = await DeleteAsync("gone");

        Assert.Equal("true", deleted.DeleteMarker);
        Assert.False(string.IsNullOrEmpty(deleted.VersionId));
        Assert.NotEqual(v1, deleted.VersionId);

        var get = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("gone"));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal("NoSuchKey", get.ErrorCode);
        var head = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => S3.GetObjectMetadataAsync(Bucket, "gone", Ct));
        Assert.Equal(HttpStatusCode.NotFound, head.StatusCode);

        var listed = await S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket }, Ct);
        Assert.Equal(["neighbour"], listed.S3Objects.Select(o => o.Key));

        Assert.Equal("kept as a version", await ReadVersionAsync("gone", v1!));
        Assert.Equal("untouched", await ReadAsync("neighbour"));

        var marker = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => S3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "gone", VersionId = deleted.VersionId }, Ct));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, marker.StatusCode);
    }

    [Fact]
    public async Task Deleting_a_delete_marker_brings_the_object_back()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutVersionAsync("back", "restored");
        var marker = await DeleteAsync("back");

        var removed = await DeleteAsync("back", marker.VersionId);

        Assert.Equal("true", removed.DeleteMarker);
        Assert.Equal(marker.VersionId, removed.VersionId);
        Assert.Equal("restored", await ReadAsync("back"));
        Assert.Equal("restored", await ReadVersionAsync("back", v1!));
    }

    [Fact]
    public async Task Deleting_one_version_leaves_other_versions_and_keys_alone()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutVersionAsync("multi", "one");
        var v2 = await PutVersionAsync("multi", "two");
        var v3 = await PutVersionAsync("multi", "three");
        var other = await PutVersionAsync("multi-other", "other");

        var middle = await DeleteAsync("multi", v2);

        Assert.True(string.IsNullOrEmpty(middle.DeleteMarker));
        Assert.Equal(v2, middle.VersionId);
        Assert.Equal("one", await ReadVersionAsync("multi", v1!));
        Assert.Equal("three", await ReadVersionAsync("multi", v3!));
        Assert.Equal("three", await ReadAsync("multi"));
        Assert.Equal("other", await ReadVersionAsync("multi-other", other!));
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadVersionAsync("multi", v2!));
        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal("NoSuchVersion", error.ErrorCode);

        await DeleteAsync("multi", v3);
        Assert.Equal("one", await ReadAsync("multi")); // the newest remaining version becomes current
    }

    [Fact]
    public async Task Suspended_bucket_writes_and_deletes_the_null_version()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutVersionAsync("susp", "versioned");
        await SetVersioningAsync(VersionStatus.Suspended);

        AssertNullVersionId(await PutVersionAsync("susp", "null one"));
        AssertNullVersionId(await PutVersionAsync("susp", "null two"));
        Assert.Equal("null two", await ReadVersionAsync("susp", "null")); // the second write replaced the null version
        Assert.Equal("versioned", await ReadVersionAsync("susp", v1!));

        var deleted = await DeleteAsync("susp");

        if (Backend.ReportsNullVersionId)
        {
            Assert.Equal("true", deleted.DeleteMarker); // MinIO sends neither header for a null delete marker
        }

        AssertNullVersionId(deleted.VersionId);
        var current = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("susp"));
        Assert.Equal("NoSuchKey", current.ErrorCode);
        var nullVersion = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadVersionAsync("susp", "null"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, nullVersion.StatusCode); // the null version is now the marker
        Assert.Equal("versioned", await ReadVersionAsync("susp", v1!));

        await DeleteAsync("susp", "null"); // removing the null marker makes the newest version with an id current again
        Assert.Equal("versioned", await ReadAsync("susp"));

        await SetVersioningAsync(VersionStatus.Enabled);
        var v2 = await PutVersionAsync("susp", "enabled again");

        Assert.False(string.IsNullOrEmpty(v2));
        Assert.NotEqual("null", v2);
        Assert.NotEqual(v1, v2);
        Assert.Equal("enabled again", await ReadAsync("susp"));
        Assert.Equal("versioned", await ReadVersionAsync("susp", v1!));
    }

    [Fact]
    public async Task DeleteObjects_removes_named_versions_and_reports_markers()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var a1 = await PutVersionAsync("batch-a", "a1");
        var a2 = await PutVersionAsync("batch-a", "a2");
        await PutVersionAsync("batch-b", "b1");

        var response = await S3.DeleteObjectsAsync(new DeleteObjectsRequest
        {
            BucketName = Bucket,
            Objects = [new KeyVersion { Key = "batch-a", VersionId = a2 }, new KeyVersion { Key = "batch-b" }],
        }, Ct);

        var a = Assert.Single(response.DeletedObjects, d => d.Key == "batch-a");
        Assert.Equal(a2, a.VersionId);
        Assert.NotEqual(true, a.DeleteMarker);
        var b = Assert.Single(response.DeletedObjects, d => d.Key == "batch-b");
        Assert.True(b.DeleteMarker);
        Assert.False(string.IsNullOrEmpty(b.DeleteMarkerVersionId));
        Track("batch-b", b.DeleteMarkerVersionId);

        Assert.Equal("a1", await ReadAsync("batch-a"));
        Assert.Equal("a1", await ReadVersionAsync("batch-a", a1!));
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("batch-b"));
        Assert.Equal("NoSuchKey", error.ErrorCode);
    }

    [Fact]
    public async Task CopyObject_copies_a_named_source_version()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutVersionAsync("src", "old");
        await PutVersionAsync("src", "new");

        var copy = await S3.CopyObjectAsync(new CopyObjectRequest
        {
            SourceBucket = Bucket,
            SourceKey = "src",
            SourceVersionId = v1,
            DestinationBucket = Bucket,
            DestinationKey = "dst",
        }, Ct);
        Track("dst", copy.VersionId);

        Assert.Equal(v1, copy.SourceVersionId);
        Assert.False(string.IsNullOrEmpty(copy.VersionId));
        Assert.Equal("old", await ReadAsync("dst"));
    }

    [Fact]
    public async Task Bucket_with_only_old_versions_is_not_empty()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        await PutVersionAsync("left", "x");
        await DeleteAsync("left");

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => S3.DeleteBucketAsync(Bucket, Ct));

        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
        Assert.Equal("BucketNotEmpty", error.ErrorCode);
    }
}
