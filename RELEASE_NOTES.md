#### 0.2.0 (preview) ####

Second preview: S3 object versioning and more ways to break a request in tests. New public API is listed in `PublicAPI.Unshipped.txt`; it may still change before 1.0.

- Bucket versioning: `PutBucketVersioning` / `GetBucketVersioning` with `Enabled` and `Suspended`, a version id for every write, GET, HEAD, CopyObject source and object tagging by `versionId`, delete markers, deleting a version or a marker by id, the `null` version, `DeleteObjects` with version ids. A bucket that was never versioned behaves as before. New API: `BucketVersioning`, `Bucket.Versioning`, `S3Object.VersionId`, `S3ErrorCode.NoSuchVersion`, `InMemoryBucketOptions.VersionIdGenerator` for deterministic version ids.
- ListObjectVersions (`GET /bucket?versions`) with `prefix`, `delimiter`, `max-keys`, `encoding-type=url`, `key-marker` and `version-id-marker`; paging resumes correctly even after the marker version was deleted.
- `InMemoryBucketOptions.ListPageLimit` (1 to 1000, default 1000) caps every page of ListObjects, ListObjectsV2, ListObjectVersions and ListMultipartUploads, so a test gets several pages without passing `MaxKeys`.
- Conditional deletes: `If-Match` on DeleteObject and `ETag` in DeleteObjects, checked atomically against the current version (412 `PreconditionFailed` on a mismatch). The directory-bucket conditions (`x-amz-if-match-size`, `x-amz-if-match-last-modified-time`) answer 501.
- Faults after the operation: `Faults.ThrowAfter(...)` lets the operation run and then throws, so the client sees a transport failure for a write that happened; `Faults.Truncate(..., length)` cuts a successful response body after `length` bytes.
- The request log records the AWS SDK's invocation id and attempt number (`RecordedRequest.InvocationId`, `Attempt`), so retries of one call can be told apart.
- Behaviour change in `InMemoryBucket.Hosting`: a fault that throws (`Throw`, `ThrowAfter`, and the `MaxTotalBytes` exception) now drops the TCP connection instead of answering 500, the same transport failure a client gets in-process.

#### 0.1.0 (preview) ####

First preview. The public API is tracked in `PublicAPI.*.txt` and checked by package validation; it may still change before 1.0.

- `InMemoryBucket`: an in-process S3 server behind an `HttpMessageHandler`. Buckets, PutObject, GetObject (ranges, conditional headers), HeadObject, DeleteObject, DeleteObjects, CopyObject, ListObjects v1 and v2, multipart uploads, ListMultipartUploads, ListParts, object tags, conditional writes (`If-None-Match: *`, `If-Match`), server-side encryption headers. S3's key, metadata and tag limits apply. Features the fake cannot honour answer 501 instead of being ignored.
- `aws-chunked` uploads with trailing checksums (the AWS SDK for .NET 4.x default), Content-MD5 and CRC32, CRC32C, CRC64NVME, SHA-1 and SHA-256 checksums, presigned URLs with expiry, and an optional strict mode that verifies SigV4 signatures.
- Test hooks: `Seed()` with `SeedOptions`, `GetObject()`/`ListKeys()`, fault injection (`Faults`), a request log (`Requests`), `ILogger` tracing, `Reset()`, `MaxTotalBytes`, a `TimeProvider` and deterministic upload ids for repeatable responses.
- `InMemoryBucket.AwsSdk`: `AddInMemoryBucket()` replaces `IAmazonS3` in DI; works with AWSSDK.S3 4.0.13.1 or later 4.x, including `TransferUtility`.
- `InMemoryBucket.Http`: `AddInMemoryBucketHandler()` makes the fake the primary handler of an `IHttpClientFactory` client, for the MinIO SDK or a hand-written S3 client.
- `InMemoryBucket.Hosting`: serves the fake over Kestrel on a loopback port, or mounts it on an ASP.NET Core pipeline, for the AWS CLI and other processes.
- Libraries target net8.0 and depend on the lowest versions they work with (`Microsoft.Extensions.*` 8.0.0).
- The same contract test suite runs against the fake (in-process and over TCP) and a real MinIO; approved snapshots guard the wire format of every operation and error code. Differences from S3 are listed in KNOWN_DIFFERENCES.md.
