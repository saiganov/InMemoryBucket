using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace InMemoryBucket.ContractTests;

/// <summary>
/// Conditional deletes: <c>If-Match</c> on DeleteObject and the <c>ETag</c> element of DeleteObjects. S3 checks the condition
/// against the key's current version only. MinIO ignores the condition and deletes anyway (see
/// <see cref="S3Backend.EnforcesConditionalDeletes"/>), so the refusals are asserted where the backend enforces them.
/// </summary>
public abstract partial class S3ContractTests
{
    private async Task<PutObjectResponse> PutTrackedAsync(string key, string body)
    {
        var response = await S3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, Ct);
        Track(key, string.IsNullOrEmpty(response.VersionId) ? "null" : response.VersionId);
        return response;
    }

    private Task<DeleteObjectResponse> DeleteIfMatchAsync(string key, string ifMatch, string? versionId = null)
        => S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key, IfMatch = ifMatch, VersionId = versionId }, Ct);

    private async Task<string> ETagAsync(string key)
        => (await S3.GetObjectMetadataAsync(Bucket, key, Ct)).ETag;

    private async Task AssertDeleteRefusedAsync(string key, string ifMatch, HttpStatusCode status, string code, string? versionId = null)
    {
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => DeleteIfMatchAsync(key, ifMatch, versionId));
        Assert.Equal(status, error.StatusCode);
        Assert.Equal(code, error.ErrorCode);
    }

    [Fact]
    public async Task DeleteObject_with_If_Match_deletes_only_the_object_it_names()
    {
        var original = await PutTrackedAsync("receipt", "original");
        var replacement = await PutTrackedAsync("receipt", "replaced by hand");

        if (Backend.EnforcesConditionalDeletes)
        {
            await AssertDeleteRefusedAsync("receipt", original.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            Assert.Equal("replaced by hand", await ReadAsync("receipt"));
            Assert.Equal(replacement.ETag, await ETagAsync("receipt"));

            var deleted = await DeleteIfMatchAsync("receipt", replacement.ETag);
            Assert.Equal(HttpStatusCode.NoContent, deleted.HttpStatusCode);
        }
        else
        {
            // MinIO ignores the condition: the stale ETag deletes the replacement.
            var ignored = await DeleteIfMatchAsync("receipt", original.ETag);
            Assert.Equal(HttpStatusCode.NoContent, ignored.HttpStatusCode);
        }


        var gone = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("receipt"));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task DeleteObject_with_If_Match_star_deletes_any_existing_object()
    {
        await PutTrackedAsync("any", "whatever");

        var deleted = await DeleteIfMatchAsync("any", "*");

        Assert.Equal(HttpStatusCode.NoContent, deleted.HttpStatusCode);
        Assert.Empty((await S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = "any" }, Ct)).S3Objects ?? []);
    }

    [Fact]
    public async Task DeleteObject_with_If_Match_on_a_missing_key_is_NoSuchKey()
    {
        var other = await PutTrackedAsync("present", "x");

        if (Backend.EnforcesConditionalDeletes)
        {
            await AssertDeleteRefusedAsync("absent", other.ETag, HttpStatusCode.NotFound, "NoSuchKey");
            await AssertDeleteRefusedAsync("absent", "*", HttpStatusCode.NotFound, "NoSuchKey");
        }

        // Without the header a missing key is still a quiet 204.
        var unconditional = await S3.DeleteObjectAsync(Bucket, "absent", Ct);
        Assert.Equal(HttpStatusCode.NoContent, unconditional.HttpStatusCode);
        Assert.Equal("x", await ReadAsync("present"));
    }

    [Fact]
    public async Task DeleteObject_with_If_Match_in_a_versioned_bucket_checks_the_current_version()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutTrackedAsync("doc", "one");
        var v2 = await PutTrackedAsync("doc", "two");

        if (Backend.EnforcesConditionalDeletes)
        {
            await AssertDeleteRefusedAsync("doc", v1.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            Assert.Equal("two", await ReadAsync("doc"));
        }

        var deleted = await S3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = "doc", IfMatch = v2.ETag }, Ct);
        Track("doc", deleted.VersionId);
        Assert.Equal("true", deleted.DeleteMarker);
        Assert.Equal("two", await ReadVersionAsync("doc", v2.VersionId));

        if (Backend.EnforcesConditionalDeletes)
        {
            // The current version is a delete marker: the object does not exist, so even "*" does not match.
            await AssertDeleteRefusedAsync("doc", "*", HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            await AssertDeleteRefusedAsync("doc", v2.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed");
        }
    }

    /// <summary>
    /// With a version id the condition is still evaluated against the current version (AWS: conditions "only apply to the
    /// current version"); the named version is what gets deleted. AWS does not document this combination further.
    /// </summary>
    [Fact]
    public async Task DeleteObject_with_If_Match_and_an_older_version_id_checks_the_current_version()
    {
        await SetVersioningAsync(VersionStatus.Enabled);
        var v1 = await PutTrackedAsync("history", "one");
        var v2 = await PutTrackedAsync("history", "two");

        if (Backend.EnforcesConditionalDeletes)
        {
            await AssertDeleteRefusedAsync("history", v1.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed", versionId: v1.VersionId);
            Assert.Equal("one", await ReadVersionAsync("history", v1.VersionId));
        }

        var deleted = await DeleteIfMatchAsync("history", v2.ETag, versionId: v1.VersionId);

        Assert.Equal(v1.VersionId, deleted.VersionId);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadVersionAsync("history", v1.VersionId))).StatusCode);
        Assert.Equal("two", await ReadAsync("history"));
    }

    [Fact]
    public async Task DeleteObject_with_If_Match_on_the_null_version()
    {
        await SetVersioningAsync(VersionStatus.Suspended);
        var stale = await PutTrackedAsync("nullable", "first");
        var current = await PutTrackedAsync("nullable", "second");
        AssertNullVersionId(current.VersionId);

        if (Backend.EnforcesConditionalDeletes)
        {
            await AssertDeleteRefusedAsync("nullable", stale.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed");
            await AssertDeleteRefusedAsync("nullable", stale.ETag, HttpStatusCode.PreconditionFailed, "PreconditionFailed", versionId: "null");
            Assert.Equal("second", await ReadVersionAsync("nullable", "null"));
        }

        var deleted = await DeleteIfMatchAsync("nullable", current.ETag, versionId: "null");

        Assert.Equal(HttpStatusCode.NoContent, deleted.HttpStatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => ReadAsync("nullable"))).StatusCode);
    }

    [Fact]
    public async Task DeleteObjects_with_ETags_deletes_matching_keys_and_reports_the_rest()
    {
        var match = await PutTrackedAsync("batch/match", "m");
        var star = await PutTrackedAsync("batch/star", "s");
        var stale = await PutTrackedAsync("batch/stale", "old");
        await PutTrackedAsync("batch/stale", "new");

        var request = new DeleteObjectsRequest
        {
            BucketName = Bucket,
            Objects =
            [
                new KeyVersion { Key = "batch/match", ETag = match.ETag },
                new KeyVersion { Key = "batch/star", ETag = "*" },
                new KeyVersion { Key = "batch/stale", ETag = stale.ETag },
                new KeyVersion { Key = "batch/missing", ETag = star.ETag },
            ],
        };

        if (!Backend.EnforcesConditionalDeletes)
        {
            // MinIO ignores the ETags: every existing key is deleted, the stale one included.
            await S3.DeleteObjectsAsync(request, Ct);
            Assert.Empty((await S3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = Bucket, Prefix = "batch/" }, Ct)).S3Objects ?? []);
            return;
        }

        var failure = await Assert.ThrowsAsync<DeleteObjectsException>(() => S3.DeleteObjectsAsync(request, Ct));
        var response = failure.Response;

        Assert.Equal(["batch/match", "batch/star"], response.DeletedObjects.Select(d => d.Key).Order());
        var errors = response.DeleteErrors.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => (e.Key, e.Code)).ToList();
        Assert.Equal([("batch/missing", "NoSuchKey"), ("batch/stale", "PreconditionFailed")], errors);
        Assert.Equal("new", await ReadAsync("batch/stale"));
    }
}
