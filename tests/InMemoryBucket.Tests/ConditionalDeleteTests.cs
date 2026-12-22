using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using InMemoryBucket.AwsSdk;
using InMemoryBucket.Core;
using InMemoryBucket.Protocol;

namespace InMemoryBucket.Tests;

/// <summary>
/// Conditional deletes as the fake sees them: what the request log records and that the ETag check and the delete are one
/// step for concurrent writers. The S3 behaviour itself is in the contract suite.
/// </summary>
public sealed class ConditionalDeleteTests : IDisposable
{
    private const string Bucket = "backups";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly InMemoryBucketServer _server;
    private readonly AmazonS3Client _s3;

    public ConditionalDeleteTests()
    {
        _server = new InMemoryBucketServer(o => o.CreateBuckets(Bucket));
        _s3 = _server.CreateClient();
    }

    public void Dispose()
    {
        _s3.Dispose();
        _server.Dispose();
    }

    private async Task<string> PutAsync(string key, string body)
        => (await _s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = body }, Ct)).ETag;

    private Task<DeleteObjectResponse> DeleteAsync(string key, string? ifMatch)
        => _s3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = Bucket, Key = key, IfMatch = ifMatch }, Ct);

    [Fact]
    public async Task Request_log_shows_the_If_Match_header_and_the_outcome()
    {
        var stale = await PutAsync("receipt", "original");
        var current = await PutAsync("receipt", "replaced");
        _server.Requests.Clear();

        await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => DeleteAsync("receipt", stale));
        await DeleteAsync("receipt", current);
        await DeleteAsync("receipt", ifMatch: null);

        var deletes = _server.Requests.ToList();
        Assert.All(deletes, r => Assert.Equal(S3Operation.DeleteObject, r.Operation));
        Assert.Equal([stale, current, null], deletes.Select(r => r.Header("If-Match")));
        Assert.Equal([412, 204, 204], deletes.Select(r => r.StatusCode));
        Assert.Equal(["PreconditionFailed", null, null], deletes.Select(r => r.ErrorCode));
    }

    [Fact]
    public async Task Refused_delete_leaves_the_replacement_byte_for_byte()
    {
        var stale = await PutAsync("receipt", "original");
        var current = await PutAsync("receipt", "replaced by hand");
        var before = _server.GetObject(Bucket, "receipt")!;

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => DeleteAsync("receipt", stale));

        Assert.Equal(HttpStatusCode.PreconditionFailed, error.StatusCode);
        var after = _server.GetObject(Bucket, "receipt")!;
        Assert.Same(before, after);
        Assert.Equal(current, after.ETag);
    }

    /// <summary>
    /// The Tracker scenario, deterministic: a replacement PUT starts exactly between the conditional delete's ETag check and
    /// the removal. It must wait for the delete and land afterwards, so the key ends up holding the replacement. A check
    /// made outside the bucket's write lock lets the PUT finish inside the window, and the delete then removes it.
    /// </summary>
    [Fact]
    public async Task A_replacement_written_between_check_and_delete_waits_and_survives()
    {
        var original = await PutAsync("receipt", "original");
        var bucket = _server.Store.GetBucket(Bucket);
        Task<string>? replacement = null;
        var finishedInsideWindow = false;
        bucket.DeleteConditionChecked = _ =>
        {
            bucket.DeleteConditionChecked = null;
            replacement = Task.Run(() => PutAsync("receipt", "replacement"), Ct);
            finishedInsideWindow = replacement.Wait(TimeSpan.FromMilliseconds(500), Ct);
        };

        var deleted = await DeleteAsync("receipt", original);
        var replacementETag = await replacement!;

        Assert.False(finishedInsideWindow, "The replacement PUT completed while the conditional delete was between check and removal.");
        Assert.Equal(HttpStatusCode.NoContent, deleted.HttpStatusCode);
        Assert.Equal("replacement", ReadBody("receipt"));
        Assert.Equal(replacementETag, _server.GetObject(Bucket, "receipt")!.ETag);
    }

    /// <summary>
    /// The Tracker scenario under contention: a conditional delete with the ETag a backup receipt recorded races with an
    /// unconditional replacement of the same key. Whichever lands first, the replacement must survive: either the delete
    /// went first and the PUT recreated the key, or the PUT went first and the delete answered 412. A check made outside
    /// the bucket's write lock would sometimes see the old ETag and then remove the replacement.
    /// </summary>
    [Fact]
    public async Task Conditional_delete_never_removes_a_replacement_written_concurrently()
    {
        for (var round = 0; round < 300; round++)
        {
            var key = "race-" + round;
            var original = await PutAsync(key, "original");
            using var start = new ManualResetEventSlim();

            var delete = Task.Run(async () =>
            {
                start.Wait(Ct);
                try
                {
                    return (int)(await DeleteAsync(key, original)).HttpStatusCode;
                }
                catch (AmazonS3Exception e)
                {
                    return (int)e.StatusCode;
                }
            }, Ct);
            var replace = Task.Run(async () =>
            {
                start.Wait(Ct);
                await PutAsync(key, "replacement");
            }, Ct);

            start.Set();
            await replace;
            var status = await delete;

            Assert.True(status is 204 or 412, $"Round {round}: unexpected status {status}.");
            Assert.Equal("replacement", ReadBody(key));
        }
    }

    /// <summary>
    /// A conditional delete racing with a conditional replacement (PutObject with If-Match) that saw the same ETag: exactly
    /// one of them wins. Either the key is gone and the PUT failed, or the replacement is there and the delete failed.
    /// </summary>
    [Fact]
    public async Task Conditional_delete_and_conditional_replacement_never_both_win()
    {
        for (var round = 0; round < 300; round++)
        {
            var key = "cas-" + round;
            var original = await PutAsync(key, "original");
            using var start = new ManualResetEventSlim();

            var delete = Task.Run(() => SucceedsAsync(start, () => DeleteAsync(key, original)), Ct);
            var replace = Task.Run(() => SucceedsAsync(start, () => _s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = key, ContentBody = "replacement", IfMatch = original }, Ct)), Ct);

            start.Set();
            var (deleted, replaced) = (await delete, await replace);

            Assert.True(deleted ^ replaced, $"Round {round}: delete {(deleted ? "won" : "lost")}, replacement {(replaced ? "won" : "lost")}.");
            Assert.Equal(replaced ? "replacement" : null, _server.GetObject(Bucket, key) is null ? null : ReadBody(key));
        }
    }

    [Theory]
    [InlineData("x-amz-if-match-size", "5")]
    [InlineData("x-amz-if-match-last-modified-time", "Mon, 21 Dec 2026 10:00:00 GMT")]
    public async Task Directory_bucket_delete_conditions_answer_501(string header, string value)
    {
        await PutAsync("k", "hello");
        using var http = _server.CreateHttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Delete, $"/{Bucket}/k");
        request.Headers.TryAddWithoutValidation(header, value);

        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.NotNull(_server.GetObject(Bucket, "k"));
    }

    [Theory]
    [InlineData("<Size>5</Size>")]
    [InlineData("<LastModifiedTime>2026-12-21T10:00:00.000Z</LastModifiedTime>")]
    public async Task Directory_bucket_conditions_in_DeleteObjects_answer_501(string condition)
    {
        await PutAsync("k", "hello");
        var body = $"<Delete><Object><Key>k</Key>{condition}</Object></Delete>";
        using var http = _server.CreateHttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{Bucket}?delete") { Content = new StringContent(body) };
        request.Content.Headers.ContentMD5 = System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(body));

        using var response = await http.SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.NotNull(_server.GetObject(Bucket, "k"));
    }

    private static async Task<bool> SucceedsAsync<T>(ManualResetEventSlim start, Func<Task<T>> call)
    {
        start.Wait(Ct);
        try
        {
            await call();
            return true;
        }
        catch (AmazonS3Exception e) when (e.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private string ReadBody(string key)
        => System.Text.Encoding.UTF8.GetString(_server.GetObject(Bucket, key)!.Data.Span);
}
