using Amazon.S3;

namespace InMemoryBucket.ContractTests;

public enum S3Flavor
{
    /// <summary>InMemoryBucket itself.</summary>
    InMemory,

    /// <summary>A real MinIO server, the reference implementation the contract is checked against.</summary>
    MinIO,
}

/// <summary>
/// What a contract test run needs from a backend: a client and the few places where documented behaviour legitimately differs.
/// Differences are listed in KNOWN_DIFFERENCES.md; a test branches on them instead of being skipped.
/// </summary>
public abstract class S3Backend
{
    public abstract S3Flavor Flavor { get; }

    public abstract IAmazonS3 Client { get; }

    /// <summary>AWS answers 200 to a repeated CreateBucket in us-east-1 only; MinIO answers 409 everywhere.</summary>
    public virtual bool RepeatedCreateBucketConflicts => Flavor == S3Flavor.MinIO;

    /// <summary>
    /// AWS lists in-progress uploads under any prefix and rolls them up by delimiter. MinIO deliberately answers only for a
    /// prefix equal to an exact key, so TransferUtility.AbortMultipartUploadsAsync is a no-op there.
    /// </summary>
    public virtual bool ListsMultipartUploadsByPrefix => Flavor != S3Flavor.MinIO;

    /// <summary>
    /// When the number of keys is a multiple of max-keys, AWS ends the listing on the last full page. MinIO may need one
    /// more, empty page to notice it is done.
    /// </summary>
    public virtual bool MayReturnTrailingEmptyPage => Flavor == S3Flavor.MinIO;

    /// <summary>
    /// AWS encrypts every new object with SSE-S3 and says so in <c>x-amz-server-side-encryption: AES256</c>. MinIO without a
    /// KMS stores objects unencrypted and sends no such header (or sends it empty, which the SDK surfaces as an empty value).
    /// </summary>
    public virtual bool ReportsDefaultEncryption => Flavor != S3Flavor.MinIO;

    /// <summary>
    /// The error code for a tag set over the 10-tag limit. AWS answers <c>InvalidTag</c>; MinIO answers <c>BadRequest</c>
    /// (same 400 status). Over-long tag keys and values are <c>InvalidTag</c> on both.
    /// </summary>
    public virtual string TooManyTagsErrorCode => Flavor == S3Flavor.MinIO ? "BadRequest" : "InvalidTag";

    /// <summary>
    /// AWS sends <c>x-amz-version-id: null</c> when a write or read touches the <c>null</c> version (written before versioning
    /// or while it is suspended), and <c>x-amz-delete-marker: true</c> when a delete in a suspended bucket leaves a
    /// <c>null</c> delete marker. MinIO omits both headers for the null version, so the SDK reports neither.
    /// </summary>
    public virtual bool ReportsNullVersionId => Flavor != S3Flavor.MinIO;

    /// <summary>
    /// AWS honours <c>If-Match</c> on DeleteObject and the <c>ETag</c> element of DeleteObjects: 412 for an ETag that is not
    /// the current version's, 404 for a key with no versions. MinIO ignores both and deletes anyway.
    /// </summary>
    public virtual bool EnforcesConditionalDeletes => Flavor != S3Flavor.MinIO;
}
