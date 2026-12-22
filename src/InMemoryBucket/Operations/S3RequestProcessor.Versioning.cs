using InMemoryBucket.Core;
using InMemoryBucket.Protocol;

namespace InMemoryBucket.Operations;

internal sealed partial class S3RequestProcessor
{
    /// <summary>An empty <c>VersioningConfiguration</c> for a bucket that was never versioned; otherwise its <c>Status</c>.</summary>
    private S3Response GetBucketVersioning(S3Request request)
    {
        var bucket = RequireBucket(request);
        var body = S3Xml.Document("VersioningConfiguration", w =>
        {
            if (bucket.Versioning != BucketVersioning.Unversioned)
            {
                w.Element("Status", bucket.Versioning.ToString());
            }
        });

        return Xml(200, body);
    }

    /// <summary>
    /// <c>Status</c> must be <c>Enabled</c> or <c>Suspended</c>, as on S3. MFA delete needs a hardware token the fake has
    /// no notion of, so asking to enable it answers 501.
    /// </summary>
    private S3Response PutBucketVersioning(S3Request request)
    {
        var bucket = RequireBucket(request);
        VerifyUploadIntegrity(request, request.Body.Span);

        var root = ParseXmlBody(request.Body, "VersioningConfiguration");
        if (string.Equals(ChildValue(root, "MfaDelete"), "Enabled", StringComparison.Ordinal))
        {
            throw new S3Exception(S3ErrorCode.NotImplemented, "InMemoryBucket does not implement MFA delete.", request.Resource);
        }

        var status = ChildValue(root, "Status") switch
        {
            "Enabled" => BucketVersioning.Enabled,
            "Suspended" => BucketVersioning.Suspended,
            _ => throw new S3Exception(S3ErrorCode.MalformedXML),
        };

        bucket.SetVersioning(status);
        return new S3Response { StatusCode = 200 };
    }
}
