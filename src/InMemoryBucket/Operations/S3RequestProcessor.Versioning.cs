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

    /// <summary>
    /// ListObjectVersions: versions and delete markers in one sequence, keys in order and each key's versions newest first,
    /// paged by <c>key-marker</c> and <c>version-id-marker</c>. The <c>null</c> version is listed as <c>VersionId</c> "null".
    /// </summary>
    private S3Response ListObjectVersions(S3Request request)
    {
        var bucket = RequireBucket(request);
        var query = new ListVersionsQuery(
            Prefix: request.QueryValue("prefix") ?? string.Empty,
            Delimiter: request.QueryValue("delimiter"),
            MaxKeys: ParseMaxKeys(request),
            KeyMarker: request.QueryValue("key-marker"),
            VersionIdMarker: request.QueryValue("version-id-marker"));
        var urlEncode = string.Equals(request.QueryValue("encoding-type"), "url", StringComparison.OrdinalIgnoreCase);
        string Enc(string value) => urlEncode ? S3UrlEncode(value) : value;

        var result = bucket.ListObjectVersions(query);
        var body = S3Xml.Document("ListVersionsResult", w =>
        {
            w.Element("Name", bucket.Name);
            w.Element("Prefix", Enc(query.Prefix));
            w.Element("KeyMarker", query.KeyMarker is null ? string.Empty : Enc(query.KeyMarker));
            w.Element("VersionIdMarker", query.VersionIdMarker ?? string.Empty);
            if (result.NextKeyMarker is not null) w.Element("NextKeyMarker", Enc(result.NextKeyMarker));
            if (result.NextVersionIdMarker is not null) w.Element("NextVersionIdMarker", result.NextVersionIdMarker);
            w.Element("MaxKeys", query.MaxKeys);
            if (query.Delimiter is not null) w.Element("Delimiter", Enc(query.Delimiter));
            if (urlEncode) w.Element("EncodingType", "url");
            w.Element("IsTruncated", result.IsTruncated);

            foreach (var (version, isLatest) in result.Versions)
            {
                w.WriteStartElement(version.IsDeleteMarker ? "DeleteMarker" : "Version");
                w.Element("Key", Enc(version.Key));
                w.Element("VersionId", VersionIds.ToWire(version.VersionId));
                w.Element("IsLatest", isLatest);
                w.Element("LastModified", S3Xml.Iso8601(version.LastModified));
                if (version.Object is { } obj)
                {
                    w.Element("ETag", obj.ETag);
                    w.Element("Size", obj.Size);
                    w.Element("StorageClass", obj.Attributes.StorageClass);
                }

                WriteOwner(w, "Owner");
                w.WriteEndElement();
            }

            foreach (var prefix in result.CommonPrefixes)
            {
                w.WriteStartElement("CommonPrefixes");
                w.Element("Prefix", Enc(prefix));
                w.WriteEndElement();
            }
        });

        return Xml(200, body);
    }
}
