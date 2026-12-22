# Known differences

InMemoryBucket follows the AWS S3 documentation. Where MinIO (the reference server the contract suite runs against nightly) or
the fake deliberately behave differently, the difference is listed here and the contract test branches on a flag of
`S3Backend` instead of being skipped.

| Behaviour | AWS S3 / InMemoryBucket | MinIO | Contract flag |
|---|---|---|---|
| Repeated `CreateBucket` on a bucket you own | 200 in `us-east-1`, 409 `BucketAlreadyOwnedByYou` elsewhere. The fake follows `InMemoryBucketOptions.Region`. | Always 409 | `RepeatedCreateBucketConflicts` |
| `ListMultipartUploads` with a prefix or delimiter | Lists every in-progress upload under the prefix and rolls keys up by delimiter, so `TransferUtility.AbortMultipartUploadsAsync` works. | Answers only when the prefix is an exact key; a bucket-wide listing is empty. Documented MinIO simplification. | `ListsMultipartUploadsByPrefix` |
| Default encryption | Every object is reported as SSE-S3: `x-amz-server-side-encryption: AES256` on writes and reads. KMS settings (`aws:kms`, key id, bucket key) are stored and echoed; nothing is encrypted in memory. | Without a KMS configured, no encryption header is sent, or it is sent empty. | `ReportsDefaultEncryption` |
| `PutObjectTagging` with more than 10 tags | 400 `InvalidTag`. | 400 `BadRequest`. Over-long keys and values are `InvalidTag` on both. | `TooManyTagsErrorCode` |
| `ListObjectsV2` when the key count is a multiple of `max-keys` | The last full page has `IsTruncated=false`. | One more, empty page is returned before `IsTruncated=false`. | `MayReturnTrailingEmptyPage` |
| `If-Match` on DeleteObject, `ETag` in DeleteObjects | Conditional delete: 412 `PreconditionFailed` when the ETag is not the current version's, 404 `NoSuchKey` for a key with no versions. | Ignored; the object is deleted anyway. | `EnforcesConditionalDeletes` |
| Writes, reads and deletes of the `null` version (before versioning, or while it is suspended) | `x-amz-version-id: null` in the response, plus `x-amz-delete-marker: true` when a delete leaves a `null` marker. | Neither header, so the SDK reports no version id and no marker. The bucket state is the same. | `ReportsNullVersionId` |

## Fake-only behaviour

- Unknown or unsupported operations (bucket `?tagging`, UploadPartCopy) answer `501 NotImplemented` naming the operation, so a test fails loudly instead of passing by accident. The same goes for headers asking for features the fake cannot honour: SSE-C (`x-amz-server-side-encryption-customer-*`), Object Lock (`x-amz-object-lock-*`), `x-amz-website-redirect-location`, `x-amz-write-offset-bytes`, reading one part with `?partNumber`, and the directory-bucket conditional deletes by size or modification time (the `x-amz-if-match-size` and `x-amz-if-match-last-modified-time` headers, and `Size` or `LastModifiedTime` on a DeleteObjects key).
- Any other `x-amz-*` request header the fake does not use (an ACL grant, for example) is ignored and reported once per header name as a warning through `Options.Logger`.
- Signatures are parsed but not verified unless `ValidateSignatures` is on; by default any credentials work. In strict mode the region in the credential scope must equal `Options.Region` (S3 answers `AuthorizationHeaderMalformed` too), SigV2 is refused with `InvalidRequest` as in new AWS regions, and chunk signatures inside `aws-chunked` bodies are not checked.
- Presigned URL expiry is checked before the signature, so an expired URL is `AccessDenied: Request has expired` even when tampered. The clock is `Options.TimeProvider`, not the wall clock.
- Over Kestrel (`InMemoryBucket.Hosting`) `bucket.localhost:port` is treated as virtual-hosted addressing; S3 and MinIO need a DNS name that points at them.
- The 2 KB user-metadata limit counts the UTF-8 bytes of each name without `x-amz-meta-` plus its value, as the AWS documentation describes. MinIO counts the prefix as well, so the contract test stays clear of the exact boundary; `CoreTests` pins it.
- `CRC64NVME` checksums are accepted and stored but not verified.
- Version ids are random 32-character strings unless `Options.VersionIdGenerator` makes them; they carry no order or time. A version id the bucket does not hold is `404 NoSuchVersion` whatever its format, where S3 answers `400 InvalidArgument` for ids it could never have issued. Deleting an unknown version id is a 204 that removes nothing, as on S3. ListObjectVersions orders a key's versions by when the fake stored them, as S3 does. A `version-id-marker` naming a version deleted since the last page still resumes right after it, as long as the key has versions left; an id the key does not know resumes at the next key. A `null` marker always means the key's current `null` version, so if that version was replaced between pages, the next page may repeat some of the key's versions. `PutBucketVersioning` with `MfaDelete=Enabled` answers 501, since there is no MFA device to check.
- `Options.ListPageLimit` caps the entries per listing page below S3's 1000 when a test lowers it; S3 has no such setting.
- Keys returned with `encoding-type=url` are encoded the way S3 does it (space is `+`, `/` is kept, everything else percent-encoded); the AWS SDK for .NET does not decode them, so use `WebUtility.UrlDecode`.
