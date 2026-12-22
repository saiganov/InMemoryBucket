using InMemoryBucket.Core;
using InMemoryBucket.Protocol;

namespace InMemoryBucket.Operations;

internal sealed partial class S3RequestProcessor
{
    private S3Response GetObjectTagging(S3Request request)
    {
        var bucket = RequireBucket(request);
        var obj = ObjectOf(bucket, request);
        var body = S3Xml.Document("Tagging", w =>
        {
            w.WriteStartElement("TagSet");
            foreach (var (key, value) in obj.Attributes.Tags.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                w.WriteStartElement("Tag");
                w.Element("Key", key);
                w.Element("Value", value);
                w.WriteEndElement();
            }

            w.WriteEndElement();
        });

        var response = Xml(200, body);
        AddVersionHeader(response, bucket, obj);
        return response;
    }

    private S3Response PutObjectTagging(S3Request request)
    {
        var bucket = RequireBucket(request);
        VerifyUploadIntegrity(request, request.Body.Span);

        var root = ParseXmlBody(request.Body, "Tagging", preserveWhitespace: true);
        var tagSet = root.Elements().FirstOrDefault(e => e.Name.LocalName == "TagSet") ?? throw new S3Exception(S3ErrorCode.MalformedXML);
        var tags = ObjectTags.Create(tagSet.Elements()
            .Where(e => e.Name.LocalName == "Tag")
            .Select(e => KeyValuePair.Create(
                ChildValue(e, "Key") ?? throw new S3Exception(S3ErrorCode.MalformedXML),
                ChildValue(e, "Value") ?? throw new S3Exception(S3ErrorCode.MalformedXML))));

        var tagged = bucket.SetTags(request.Key, tags, VersionIdOf(request));
        var response = new S3Response { StatusCode = 200 };
        AddVersionHeader(response, bucket, tagged);
        return response;
    }

    private S3Response DeleteObjectTagging(S3Request request)
    {
        var bucket = RequireBucket(request);
        var tagged = bucket.SetTags(request.Key, ObjectTags.Empty, VersionIdOf(request));
        var response = NoContent();
        AddVersionHeader(response, bucket, tagged);
        return response;
    }
}
