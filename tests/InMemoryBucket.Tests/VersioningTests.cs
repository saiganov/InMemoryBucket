using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using InMemoryBucket.AwsSdk;
using InMemoryBucket.Core;

namespace InMemoryBucket.Tests;

/// <summary>
/// Versioning details the shared contract suite cannot see: memory accounting, the store's view, deterministic version ids
/// and the requests the fake refuses. The S3 behaviour itself is in the contract suite.
/// </summary>
public sealed class VersioningTests : IDisposable
{
    private const string Bucket = "versions";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private int _nextVersion;
    private readonly InMemoryBucketServer _server;
    private readonly AmazonS3Client _s3;

    public VersioningTests()
    {
        _server = new InMemoryBucketServer(o =>
        {
            o.CreateBuckets(Bucket);
            o.VersionIdGenerator = () => $"v{++_nextVersion}";
        });
        _s3 = _server.CreateClient();
    }

    public void Dispose()
    {
        _s3.Dispose();
        _server.Dispose();
    }

    private Task EnableAsync() => SetVersioningAsync(VersionStatus.Enabled);

    private Task SetVersioningAsync(VersionStatus status)
        => _s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = status },
        }, Ct);

    private async Task<string> PutAsync(string key, string body)
        => (await _s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, Ct)).VersionId;

    [Fact]
    public async Task Versions_use_the_configured_generator_and_the_store_shows_the_state()
    {
        var bucket = _server.Store.GetBucket(Bucket);
        Assert.Equal(BucketVersioning.Unversioned, bucket.Versioning);
        await EnableAsync();

        Assert.Equal("v1", await PutAsync("k", "one"));
        Assert.Equal("v2", await PutAsync("k", "two"));

        Assert.Equal(BucketVersioning.Enabled, bucket.Versioning);
        Assert.Equal("v2", _server.GetObject(Bucket, "k")!.VersionId);
        Assert.Equal(1, bucket.ObjectCount);
    }

    [Fact]
    public async Task Every_version_counts_toward_TotalBytes_until_it_is_deleted()
    {
        await EnableAsync();
        var v1 = await PutAsync("k", "12345");
        var v2 = await PutAsync("k", "123");
        Assert.Equal(8, _server.Store.TotalBytes);

        await _s3.DeleteObjectAsync(Bucket, "k", Ct); // a delete marker holds no bytes
        Assert.Equal(8, _server.Store.TotalBytes);
        Assert.Null(_server.GetObject(Bucket, "k"));
        Assert.Empty(_server.ListKeys(Bucket));

        await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = "k", VersionId = v1 }, Ct);
        Assert.Equal(3, _server.Store.TotalBytes);
        await _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = "k", VersionId = v2 }, Ct);
        Assert.Equal(0, _server.Store.TotalBytes);
    }

    [Fact]
    public async Task Suspended_writes_replace_the_null_version_bytes()
    {
        await PutAsync("k", "1234567890");
        await SetVersioningAsync(VersionStatus.Suspended);

        Assert.Equal("null", await PutAsync("k", "12"));

        Assert.Equal(2, _server.Store.TotalBytes);
    }

    [Fact]
    public async Task MaxTotalBytes_counts_old_versions()
    {
        using var server = new InMemoryBucketServer(o =>
        {
            o.CreateBuckets(Bucket);
            o.MaxTotalBytes = 8;
        });
        using var s3 = server.CreateClient();
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        }, Ct);
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "k", ContentBody = "12345" }, Ct);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "k", ContentBody = "12345" }, Ct));
    }

    [Fact]
    public async Task A_generator_that_repeats_an_id_fails_loudly()
    {
        using var server = new InMemoryBucketServer(o =>
        {
            o.CreateBuckets(Bucket);
            o.VersionIdGenerator = () => "same";
        });
        using var s3 = server.CreateClient();
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        }, Ct);
        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "k", ContentBody = "x" }, Ct);

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "k", ContentBody = "y" }, Ct));

        Assert.Contains("'same'", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    public async Task A_generator_that_returns_an_unusable_id_fails_loudly(string id)
    {
        using var server = new InMemoryBucketServer(o =>
        {
            o.CreateBuckets(Bucket);
            o.VersionIdGenerator = () => id;
        });
        using var s3 = server.CreateClient();
        await s3.PutBucketVersioningAsync(new PutBucketVersioningRequest
        {
            BucketName = Bucket,
            VersioningConfig = new S3BucketVersioningConfig { Status = VersionStatus.Enabled },
        }, Ct);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "k", ContentBody = "x" }, Ct));
    }

    [Theory]
    [InlineData("<VersioningConfiguration><Status>Disabled</Status></VersioningConfiguration>", 400, "MalformedXML")]
    [InlineData("<VersioningConfiguration></VersioningConfiguration>", 400, "MalformedXML")]
    [InlineData("<Other><Status>Enabled</Status></Other>", 400, "MalformedXML")]
    [InlineData("<VersioningConfiguration><Status>Enabled</Status><MfaDelete>Enabled</MfaDelete></VersioningConfiguration>", 501, "NotImplemented")]
    public async Task PutBucketVersioning_refuses_what_S3_or_the_fake_cannot_apply(string body, int status, string code)
    {
        using var http = _server.CreateHttpClient();
        using var content = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(body));

        using var response = await http.PutAsync($"/{Bucket}?versioning", content, Ct);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Contains($"<Code>{code}</Code>", await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal(BucketVersioning.Unversioned, _server.Store.GetBucket(Bucket).Versioning);
    }

    [Fact]
    public async Task Versioning_of_a_missing_bucket_is_NoSuchBucket()
    {
        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(
            () => _s3.GetBucketVersioningAsync(new GetBucketVersioningRequest { BucketName = "missing" }, Ct));

        Assert.Equal("NoSuchBucket", error.ErrorCode);
    }

    [Fact]
    public async Task Tags_belong_to_one_version()
    {
        await EnableAsync();
        var v1 = await PutAsync("k", "one");
        await PutAsync("k", "two");

        var put = await _s3.PutObjectTaggingAsync(new PutObjectTaggingRequest
        {
            BucketName = Bucket,
            Key = "k",
            VersionId = v1,
            Tagging = new Tagging { TagSet = [new Tag { Key = "old", Value = "yes" }] },
        }, Ct);

        Assert.Equal(v1, put.VersionId);
        var old = await _s3.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = Bucket, Key = "k", VersionId = v1 }, Ct);
        Assert.Equal("old", Assert.Single(old.Tagging).Key);
        var current = await _s3.GetObjectTaggingAsync(new GetObjectTaggingRequest { BucketName = Bucket, Key = "k" }, Ct);
        Assert.Empty(current.Tagging ?? []);
    }

    [Fact]
    public async Task Multipart_uploads_create_versions()
    {
        await EnableAsync();
        var v1 = await PutAsync("big", "single part");
        var upload = await _s3.InitiateMultipartUploadAsync(Bucket, "big", Ct);
        var part = await _s3.UploadPartAsync(new UploadPartRequest
        {
            BucketName = Bucket,
            Key = "big",
            UploadId = upload.UploadId,
            PartNumber = 1,
            InputStream = new MemoryStream("multipart"u8.ToArray()),
        }, Ct);

        var completed = await _s3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
        {
            BucketName = Bucket,
            Key = "big",
            UploadId = upload.UploadId,
            PartETags = [new PartETag(1, part.ETag)],
        }, Ct);

        Assert.Equal("v2", completed.VersionId);
        using var old = await _s3.GetObjectAsync(new GetObjectRequest { BucketName = Bucket, Key = "big", VersionId = v1 }, Ct);
        Assert.Equal(11, old.ContentLength);
    }

    [Fact]
    public async Task HEAD_of_a_deleted_key_carries_the_delete_marker_header()
    {
        await EnableAsync();
        await PutAsync("k", "x");
        await _s3.DeleteObjectAsync(Bucket, "k", Ct);
        using var http = _server.CreateHttpClient();

        using var response = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/{Bucket}/k"), Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("true", response.Headers.GetValues("x-amz-delete-marker").Single());
        Assert.Equal("v2", response.Headers.GetValues("x-amz-version-id").Single());
    }

    [Fact]
    public async Task Unversioned_responses_carry_no_version_headers()
    {
        using var http = _server.CreateHttpClient();
        using var put = await http.PutAsync($"/{Bucket}/k", new StringContent("x"), Ct);
        using var get = await http.GetAsync($"/{Bucket}/k", Ct);
        using var delete = await http.DeleteAsync($"/{Bucket}/k", Ct);

        Assert.False(put.Headers.Contains("x-amz-version-id"));
        Assert.False(get.Headers.Contains("x-amz-version-id"));
        Assert.False(delete.Headers.Contains("x-amz-version-id"));
        Assert.False(delete.Headers.Contains("x-amz-delete-marker"));
    }

    [Fact]
    public async Task Reset_forgets_versioning()
    {
        await EnableAsync();
        await PutAsync("k", "x");

        _server.Reset();

        Assert.Equal(BucketVersioning.Unversioned, _server.Store.GetBucket(Bucket).Versioning);
        Assert.Equal(0, _server.Store.TotalBytes);
    }
}
