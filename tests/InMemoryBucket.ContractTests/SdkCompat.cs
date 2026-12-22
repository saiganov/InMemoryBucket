using Amazon.S3;
using Amazon.S3.Util;

namespace InMemoryBucket.ContractTests;

/// <summary>
/// SDK calls whose signature differs between the AWSSDK.S3 floor and the newest 4.x, so the tests compile on both CI legs.
/// </summary>
public static class SdkCompat
{
    /// <summary>
    /// <see cref="AmazonS3Util.DoesS3BucketExistV2Async(IAmazonS3, string)"/>. Newer SDKs add an overload with a
    /// CancellationToken, which makes xUnit1051 flag the call, but the floor version does not have it.
    /// </summary>
    public static Task<bool> DoesS3BucketExistV2Async(IAmazonS3 s3, string bucketName)
    {
#pragma warning disable xUnit1051 // The CancellationToken overload is missing from the AWSSDK.S3 floor.
        return AmazonS3Util.DoesS3BucketExistV2Async(s3, bucketName);
#pragma warning restore xUnit1051
    }
}
