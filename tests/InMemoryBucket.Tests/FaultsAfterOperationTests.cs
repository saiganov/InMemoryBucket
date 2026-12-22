using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using InMemoryBucket.AwsSdk;
using InMemoryBucket.Core;
using InMemoryBucket.Hooks;
using InMemoryBucket.Protocol;

namespace InMemoryBucket.Tests;

/// <summary>
/// Faults that let the operation run and spoil only its response: a lost confirmation of a write that happened
/// and a download cut short. Everything goes through the real AWS SDK.
/// </summary>
public sealed class FaultsAfterOperationTests : IDisposable
{
    private const string Manifest = "backups/2026-12-22/manifest.json";

    private readonly InMemoryBucketServer _server = new(o => o.CreateBuckets("backups"));
    private readonly AmazonS3Client _s3;

    public FaultsAfterOperationTests()
    {
        _s3 = _server.CreateClient();
    }

    public void Dispose()
    {
        _s3.Dispose();
        _server.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<PutObjectResponse> PutAsync(IAmazonS3 s3, string key, string body)
        => s3.PutObjectAsync(new PutObjectRequest { BucketName = "backups", Key = key, ContentBody = body }, Ct);

    private static async Task<string> ReadAsync(IAmazonS3 s3, string key)
    {
        using var response = await s3.GetObjectAsync("backups", key, Ct);
        using var reader = new StreamReader(response.ResponseStream);
        return await reader.ReadToEndAsync(Ct);
    }

    private static T Innermost<T>(Exception error)
        where T : Exception
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is T match)
            {
                return match;
            }
        }

        throw new Xunit.Sdk.XunitException($"No {typeof(T).Name} in {error}");
    }

    [Fact]
    public async Task ThrowAfter_stores_the_put_but_the_client_gets_a_transport_failure()
    {
        _server.Faults.ThrowAfter(
            r => r.Operation == S3Operation.PutObject && r.Key == Manifest,
            new HttpRequestException("connection reset after the write"),
            times: 1);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => PutAsync(_s3, Manifest, "{\"v\":1}"));

        Assert.IsNotType<AmazonS3Exception>(error);
        Assert.Equal("connection reset after the write", Innermost<HttpRequestException>(error).Message);

        // An independent client sees the write.
        using var other = _server.CreateClient();
        Assert.Equal("{\"v\":1}", await ReadAsync(other, Manifest));

        var put = _server.Requests.First();
        Assert.Equal(S3Operation.PutObject, put.Operation);
        Assert.True(put.Faulted);
        Assert.Equal(200, put.StatusCode); // what the store answered; the client never got it
        Assert.Equal(0, _server.Faults.Rules[0].Remaining);
    }

    [Fact]
    public async Task Throw_before_the_put_still_leaves_the_store_unchanged()
    {
        await PutAsync(_s3, Manifest, "old");
        _server.Faults.Throw(r => r.Operation == S3Operation.PutObject, new HttpRequestException("connection reset"), times: 1);

        await Assert.ThrowsAnyAsync<Exception>(() => PutAsync(_s3, Manifest, "new"));

        Assert.Equal("old", await ReadAsync(_s3, Manifest));
        var put = _server.Requests.ElementAt(1);
        Assert.True(put.Faulted);
        Assert.Equal(0, put.StatusCode);
    }

    [Fact]
    public async Task ThrowAfter_with_sdk_retries_stores_twice_and_the_log_shows_both_attempts_of_one_call()
    {
        _server.Options.VersionIdGenerator = () => Guid.NewGuid().ToString("N");
        using var s3 = _server.CreateClient(c => c.MaxErrorRetry = 2);
        _server.Faults.ThrowAfter(r => r.Operation == S3Operation.PutObject, new HttpRequestException("connection reset"), times: 1);

        var response = await PutAsync(s3, Manifest, "{\"v\":1}");

        Assert.Equal(HttpStatusCode.OK, response.HttpStatusCode);
        var puts = _server.Requests.Where(r => r.Operation == S3Operation.PutObject).ToList();
        Assert.Equal(2, puts.Count);
        Assert.Equal([1, 2], puts.Select(r => r.Attempt));
        Assert.NotNull(puts[0].InvocationId);
        Assert.Equal(puts[0].InvocationId, puts[1].InvocationId);
        Assert.Equal([true, false], puts.Select(r => r.Faulted));
        Assert.Equal([200, 200], puts.Select(r => r.StatusCode));
        Assert.True(puts[0].Timestamp <= puts[1].Timestamp);

        // A new call gets a new invocation id and starts again at attempt 1.
        await PutAsync(s3, "other", "x");
        var next = _server.Requests.Last!;
        Assert.Equal(1, next.Attempt);
        Assert.NotEqual(puts[0].InvocationId, next.InvocationId);
    }

    [Fact]
    public async Task Truncate_cuts_the_manifest_body_but_keeps_the_declared_length_and_the_next_get_is_whole()
    {
        var manifest = "{\"files\":[" + string.Join(",", Enumerable.Range(0, 50).Select(i => $"\"part-{i:D3}.bin\"")) + "]}";
        _server.Seed("backups", Manifest, manifest);
        _server.Faults.Truncate(r => r.Operation == S3Operation.GetObject && r.Key == Manifest, length: 100, times: 1);

        using (var cut = await _s3.GetObjectAsync("backups", Manifest, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, cut.HttpStatusCode);
            Assert.Equal(Encoding.UTF8.GetByteCount(manifest), cut.ContentLength);

            var received = new MemoryStream();
            var buffer = new byte[16];
            var error = await Assert.ThrowsAnyAsync<IOException>(async () =>
            {
                int read;
                while ((read = await cut.ResponseStream.ReadAsync(buffer, Ct)) > 0)
                {
                    received.Write(buffer, 0, read);
                }
            });

            Assert.Equal(100, received.Length);
            Assert.Equal(manifest[..100], Encoding.UTF8.GetString(received.ToArray()));
            Assert.Equal(HttpRequestError.ResponseEnded, Innermost<HttpIOException>(error).HttpRequestError);
        }

        Assert.Equal(manifest, await ReadAsync(_s3, Manifest));

        var gets = _server.Requests.Where(r => r.Operation == S3Operation.GetObject).ToList();
        Assert.Equal([true, false], gets.Select(r => r.Faulted));
        Assert.Equal([200, 200], gets.Select(r => r.StatusCode));
    }

    [Fact]
    public async Task Truncate_leaves_errors_heads_and_short_bodies_alone_without_using_up_a_firing()
    {
        _server.Seed("backups", "small", "tiny");
        _server.Seed("backups", "large", new string('x', 100));
        var rule = _server.Faults.Truncate(r => r.Operation is S3Operation.GetObject or S3Operation.HeadObject, length: 10, times: 1);

        await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.GetObjectAsync("backups", "missing", Ct));
        var head = await _s3.GetObjectMetadataAsync("backups", "large", Ct);
        Assert.Equal(100, head.ContentLength);
        Assert.Equal("tiny", await ReadAsync(_s3, "small"));

        Assert.All(_server.Requests, r => Assert.False(r.Faulted));
        Assert.Equal(1, rule.Remaining);

        await Assert.ThrowsAnyAsync<IOException>(() => ReadAsync(_s3, "large"));
        Assert.True(_server.Requests.Last!.Faulted);
        Assert.Equal(0, rule.Remaining);
    }

    [Fact]
    public async Task Truncate_does_not_stop_later_rules_from_applying()
    {
        _server.Faults.Truncate(r => true, length: 10);
        _server.Faults.Once(r => r.Operation == S3Operation.PutObject, S3ErrorCode.SlowDown);

        var error = await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => PutAsync(_s3, "k", "x"));

        Assert.Equal("SlowDown", error.ErrorCode);
        Assert.Null(_server.GetObject("backups", "k"));
    }

    [Fact]
    public async Task Truncate_to_zero_bytes_sends_headers_and_no_body()
    {
        _server.Seed("backups", Manifest, "{}");
        _server.Faults.Truncate(r => r.Operation == S3Operation.GetObject, length: 0, times: 1);

        using var cut = await _s3.GetObjectAsync("backups", Manifest, Ct);

        Assert.Equal(2, cut.ContentLength);
        await Assert.ThrowsAnyAsync<IOException>(() => new StreamReader(cut.ResponseStream).ReadToEndAsync(Ct));
    }

    [Fact]
    public void Truncate_refuses_a_negative_length()
        => Assert.Throws<ArgumentOutOfRangeException>(() => _server.Faults.Truncate(r => true, length: -1));

    [Fact]
    public async Task Rules_select_by_operation_bucket_key_and_query_and_count_down()
    {
        await _s3.PutBucketAsync("other", Ct);
        _server.Seed("backups", "a", "a");
        _server.Seed("backups", "b", "b");
        _server.Seed("other", "a", "a");
        _server.Faults.Times(
            2,
            r => r.Operation == S3Operation.GetObject && r.Bucket == "backups" && r.Key == "a" && r.Query.ContainsKey("versionId"),
            S3ErrorCode.InternalError);

        // Same key without the parameter, another key, another bucket: none match.
        Assert.Equal("a", await ReadAsync(_s3, "a"));
        Assert.Equal("b", await ReadAsync(_s3, "b"));
        using (var fromOther = await _s3.GetObjectAsync("other", "a", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, fromOther.HttpStatusCode);
        }

        var request = new GetObjectRequest { BucketName = "backups", Key = "a", VersionId = "null" };
        await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.GetObjectAsync(request, Ct));
        await Assert.ThrowsAnyAsync<AmazonS3Exception>(() => _s3.GetObjectAsync(request, Ct));
        using var third = await _s3.GetObjectAsync(request, Ct);

        Assert.Equal(HttpStatusCode.OK, third.HttpStatusCode);
        Assert.Equal(2, _server.Requests.Count(r => r.Faulted));
    }

    [Fact]
    public async Task Failing_the_second_part_of_a_multipart_upload_then_abort_with_the_same_upload_id()
    {
        _server.Faults.Throw(
            r => r.Operation == S3Operation.UploadPart && r.Query.GetValueOrDefault("partNumber") == "2",
            new HttpRequestException("connection reset"),
            times: 1);

        var start = await _s3.InitiateMultipartUploadAsync("backups", "archive.tar", Ct);
        var part1 = await _s3.UploadPartAsync(Part(start.UploadId, 1), Ct);
        await Assert.ThrowsAnyAsync<Exception>(() => _s3.UploadPartAsync(Part(start.UploadId, 2), Ct));
        await _s3.AbortMultipartUploadAsync("backups", "archive.tar", start.UploadId, Ct);

        Assert.NotNull(part1.ETag);
        Assert.Empty(_server.Store.GetBucket("backups").Uploads);
        Assert.Null(_server.GetObject("backups", "archive.tar"));
        Assert.Equal(
            [
                (S3Operation.CreateMultipartUpload, (string?)null, false),
                (S3Operation.UploadPart, start.UploadId, false),
                (S3Operation.UploadPart, start.UploadId, true),
                (S3Operation.AbortMultipartUpload, start.UploadId, false),
            ],
            _server.Requests.Select(r => (r.Operation, r.Query.GetValueOrDefault("uploadId"), r.Faulted)));

        static UploadPartRequest Part(string uploadId, int number) => new()
        {
            BucketName = "backups",
            Key = "archive.tar",
            UploadId = uploadId,
            PartNumber = number,
            InputStream = new MemoryStream(new byte[5 * 1024 * 1024]),
        };
    }

    [Fact]
    public async Task TransferUtility_aborts_with_the_same_upload_id_when_the_second_part_fails()
    {
        _server.Faults.Once(
            r => r.Operation == S3Operation.UploadPart && r.Query.GetValueOrDefault("partNumber") == "2",
            S3ErrorCode.InternalError);

        using var transfer = new TransferUtility(_s3);
        await Assert.ThrowsAnyAsync<Exception>(() => transfer.UploadAsync(new TransferUtilityUploadRequest
        {
            BucketName = "backups",
            Key = "big.bin",
            InputStream = new MemoryStream(new byte[17 * 1024 * 1024]),
            PartSize = 5 * 1024 * 1024,
        }, Ct));

        Assert.Single(_server.Requests, r => r.Operation == S3Operation.CreateMultipartUpload);
        var uploadId = _server.Requests.First(r => r.Operation == S3Operation.UploadPart).Query["uploadId"];
        Assert.Contains(_server.Requests, r => r.Operation == S3Operation.UploadPart && r.Faulted && r.Query["partNumber"] == "2" && r.Query["uploadId"] == uploadId);
        var abort = Assert.Single(_server.Requests, r => r.Operation == S3Operation.AbortMultipartUpload);
        Assert.Equal(uploadId, abort.Query["uploadId"]);
        Assert.DoesNotContain(_server.Requests, r => r.Operation == S3Operation.CompleteMultipartUpload);
        Assert.Empty(_server.Store.GetBucket("backups").Uploads);
        Assert.Null(_server.GetObject("backups", "big.bin"));
    }

    [Fact]
    public async Task Parallel_tests_with_their_own_servers_do_not_see_each_others_faults()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            using var server = new InMemoryBucketServer(o => o.CreateBuckets("backups"));
            using var s3 = server.CreateClient();
            var faulty = i % 2 == 0;
            if (faulty)
            {
                server.Faults.ThrowAfter(r => r.Operation == S3Operation.PutObject, new HttpRequestException("lost"));
            }

            Exception? error = null;
            for (var n = 0; n < 20; n++)
            {
                try
                {
                    await PutAsync(s3, $"k{n}", "x");
                }
                catch (Exception e) when (e is not AmazonS3Exception)
                {
                    error ??= e;
                }
            }

            return (faulty, failed: error is not null, stored: server.ListKeys("backups").Count, faulted: server.Requests.Count(r => r.Faulted));
        }, Ct)));

        Assert.All(results, r =>
        {
            Assert.Equal(r.faulty, r.failed);
            Assert.Equal(20, r.stored);
            Assert.Equal(r.faulty ? 20 : 0, r.faulted);
        });
    }

    [Fact]
    public async Task Attempt_and_invocation_id_are_null_for_clients_that_do_not_send_them()
    {
        using var http = _server.CreateHttpClient();
        using var response = await http.GetAsync("backups?list-type=2", Ct);

        var record = _server.Requests.Last!;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(record.Attempt);
        Assert.Null(record.InvocationId);
    }
}
