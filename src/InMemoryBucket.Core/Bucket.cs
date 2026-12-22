using System.Collections.Concurrent;
using System.Collections.Immutable;

namespace InMemoryBucket.Core;

/// <summary>
/// A bucket. Writes take <c>_gate</c> and swap an immutable <see cref="State"/>; reads and listings work on whatever snapshot they grab and never block.
/// Every key keeps its versions newest first, delete markers included. A bucket that never had versioning holds at most one
/// version per key, the <c>null</c> version, so it behaves exactly as an unversioned S3 bucket.
/// </summary>
public sealed class Bucket
{
    private const int MinPartSize = 5 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private readonly Func<string> _uploadIds;
    private readonly Func<string> _versionIds;
    private readonly StorageBudget _budget;
    private readonly ConcurrentDictionary<string, MultipartUpload> _uploads = new(StringComparer.Ordinal);
    private long _sequence;
    private bool _deleted;
    private volatile BucketVersioning _versioning;
    private volatile State _state = State.Empty;

    internal Bucket(string name, DateTimeOffset creationDate, TimeProvider clock, Func<string> uploadIds, StorageBudget budget, Func<string>? versionIds = null)
    {
        _budget = budget;
        Name = name;
        CreationDate = creationDate;
        _clock = clock;
        _uploadIds = uploadIds;
        _versionIds = versionIds ?? VersionIds.Random;
    }

    /// <summary>
    /// Test seam: runs on the deleting thread after a conditional delete's ETag check has passed and before the version is
    /// removed, still under the write lock. Lets a test start a competing write in exactly that window.
    /// </summary>
    internal Action<string>? DeleteConditionChecked { get; set; }

    /// <summary>The bucket name.</summary>
    public string Name { get; }

    /// <summary>When the bucket was created, by the server's <see cref="TimeProvider"/>.</summary>
    public DateTimeOffset CreationDate { get; }

    /// <summary>The bucket's versioning state, as GetBucketVersioning reports it.</summary>
    public BucketVersioning Versioning => _versioning;

    /// <summary>The number of objects in the bucket now: keys whose current version is an object, not a delete marker.</summary>
    public int ObjectCount => _state.Objects.Count;

    /// <summary>A consistent snapshot of every current object, in S3 key order. Older versions and delete markers are not included.</summary>
    public IReadOnlyCollection<S3Object> Objects => _state.Objects.Values.ToArray();

    /// <summary>A snapshot of the multipart uploads in progress, in no particular order.</summary>
    public IReadOnlyCollection<MultipartUpload> Uploads => _uploads.Values.ToArray();

    internal S3Object Put(string key, ReadOnlyMemory<byte> data, ObjectAttributes attributes, ChecksumSet checksums, string? checksumType = null, WriteCondition condition = default, DateTimeOffset? lastModified = null)
    {
        ObjectLimits.Check(key, attributes);
        condition.Validate();
        var obj = new S3Object(
            key,
            data,
            ETags.ForObject(data.Span),
            lastModified ?? _clock.GetUtcNow(),
            attributes,
            Checksums.Complete(checksums, data.Span),
            checksumType ?? (checksums.IsEmpty ? null : "FULL_OBJECT"));

        lock (_gate)
        {
            EnsureLive();
            condition.Check(Name, key, _state.Objects.GetValueOrDefault(key));
            return AddVersion(obj);
        }
    }

    /// <summary>
    /// Replaces the tag set of the current object, or of one version, in place, keeping its ETag and LastModified as
    /// PutObjectTagging does on S3.
    /// </summary>
    internal S3Object SetTags(string key, ImmutableDictionary<string, string> tags, string? versionId = null)
    {
        lock (_gate)
        {
            EnsureLive();
            var target = versionId is null ? Get(key) : GetObjectVersion(key, versionId);
            var updated = target with { Attributes = target.Attributes with { Tags = tags } };
            var versions = _state.Versions[key];
            var index = versions.FindIndex(v => ReferenceEquals(v.Object, target));
            Publish(key, versions.SetItem(index, versions[index] with { Object = updated }));
            return updated;
        }
    }

    /// <summary>Turns versioning on or suspends it. A bucket that has been versioned can never go back to unversioned, as on S3.</summary>
    internal void SetVersioning(BucketVersioning status)
    {
        if (status == BucketVersioning.Unversioned)
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "A bucket can be versioned or suspended, never unversioned again.");
        }

        lock (_gate)
        {
            EnsureLive();
            _versioning = status;
        }
    }

    /// <summary>
    /// Marks the bucket deleted if it holds no objects, under the write lock, so a write racing with DeleteBucket either lands
    /// first (and the delete fails with BucketNotEmpty) or fails with NoSuchBucket. It is never accepted and then lost.
    /// </summary>
    internal bool TryMarkDeleted()
    {
        lock (_gate)
        {
            if (!_state.Versions.IsEmpty)
            {
                return false; // S3 refuses to delete a bucket that still has old versions or delete markers
            }

            _deleted = true;
            return true;
        }
    }

    /// <summary>Call under <c>_gate</c>: a bucket removed from its store takes no more writes.</summary>
    private void EnsureLive()
    {
        if (_deleted)
        {
            throw new S3Exception(S3ErrorCode.NoSuchBucket, resource: "/" + Name);
        }
    }

    /// <summary>Looks up an object by key.</summary>
    /// <param name="key">The object key.</param>
    /// <param name="obj">The object when found; otherwise null.</param>
    /// <returns>True when the object exists.</returns>
    public bool TryGet(string key, out S3Object obj) => _state.Objects.TryGetValue(key, out obj!);

    /// <summary>Gets an object by key.</summary>
    /// <param name="key">The object key.</param>
    /// <returns>The object.</returns>
    /// <exception cref="S3Exception">The key does not exist (<see cref="S3ErrorCode.NoSuchKey"/>).</exception>
    public S3Object Get(string key)
        => TryGet(key, out var obj)
            ? obj
            : throw new S3Exception(S3ErrorCode.NoSuchKey, resource: "/" + Name + "/" + key)
            {
                ResponseHeaders = Latest(key) is { IsDeleteMarker: true } marker ? marker.MarkerHeaders(includeLastModified: false) : null,
            };

    /// <summary>The newest version of <paramref name="key"/>, which may be a delete marker, or null when the key has no versions.</summary>
    internal ObjectVersion? Latest(string key)
        => _state.Versions.TryGetValue(key, out var versions) ? versions[0] : null;

    /// <summary>
    /// One version of <paramref name="key"/>: an object or a delete marker. <c>"null"</c> names the version written while
    /// versioning was off or suspended, which is also the only version in a bucket that has never been versioned.
    /// </summary>
    /// <exception cref="S3Exception">No such version (<see cref="S3ErrorCode.NoSuchVersion"/>).</exception>
    internal ObjectVersion GetVersion(string key, string versionId)
    {
        var id = VersionIds.FromWire(versionId);
        if (_state.Versions.TryGetValue(key, out var versions) && versions.Find(v => v.VersionId == id) is { } version)
        {
            return version;
        }

        throw new S3Exception(S3ErrorCode.NoSuchVersion, resource: "/" + Name + "/" + key);
    }

    /// <summary>An object version; a delete marker answers 405 MethodNotAllowed, as S3 does for GET and HEAD of a marker.</summary>
    internal S3Object GetObjectVersion(string key, string versionId)
    {
        var version = GetVersion(key, versionId);
        return version.Object ?? throw new S3Exception(S3ErrorCode.MethodNotAllowed, resource: "/" + Name + "/" + key)
        {
            ResponseHeaders = version.MarkerHeaders(includeLastModified: true),
        };
    }

    /// <summary>
    /// DeleteObject. Without a version id it removes the object in an unversioned bucket, adds a delete marker in a versioned
    /// one, and replaces the <c>null</c> version with a <c>null</c> delete marker in a suspended one. With a version id it
    /// removes exactly that version, object or marker, and nothing else; an unknown id removes nothing, as on S3.
    /// <paramref name="ifMatch"/> makes it a conditional delete: it is checked against the key's current version under the
    /// same lock that removes it, so a write that lands first is never deleted by a request that saw the old ETag.
    /// </summary>
    internal DeleteOutcome Delete(string key, string? versionId = null, string? ifMatch = null)
    {
        lock (_gate)
        {
            if (ifMatch is not null)
            {
                CheckDeleteCondition(key, ifMatch.Trim());
                DeleteConditionChecked?.Invoke(key);
            }

            var versions = _state.Versions.GetValueOrDefault(key) ?? ImmutableList<ObjectVersion>.Empty;
            if (versionId is not null)
            {
                var id = VersionIds.FromWire(versionId);
                var index = versions.FindIndex(v => v.VersionId == id);
                if (index < 0)
                {
                    return new DeleteOutcome(DeleteMarker: false, VersionId: id, Versioned: true);
                }

                var removed = versions[index];
                Retire(removed);
                Publish(key, versions.RemoveAt(index));
                _budget.Release(removed.Size);
                return new DeleteOutcome(removed.IsDeleteMarker, id, Versioned: true);
            }

            switch (_versioning)
            {
                case BucketVersioning.Enabled:
                    EnsureLive();
                    var markerId = NewVersionId(versions);
                    Publish(key, versions.Insert(0, new ObjectVersion(key, markerId, _clock.GetUtcNow(), Object: null, ++_sequence)));
                    return new DeleteOutcome(DeleteMarker: true, markerId, Versioned: true);

                case BucketVersioning.Suspended:
                    EnsureLive();
                    versions = RemoveNullVersion(versions);
                    Publish(key, versions.Insert(0, new ObjectVersion(key, VersionId: null, _clock.GetUtcNow(), Object: null, ++_sequence)));
                    return new DeleteOutcome(DeleteMarker: true, VersionId: null, Versioned: true);

                default:
                    Publish(key, RemoveNullVersion(versions));
                    return new DeleteOutcome(DeleteMarker: false, VersionId: null, Versioned: false);
            }
        }
    }

    /// <summary>
    /// Call under <c>_gate</c>. S3 evaluates <c>If-Match</c> on a delete against the current version only: a key with no
    /// versions is 404 NoSuchKey, a key whose current version is a delete marker is 412 (it does not exist, so even
    /// <c>*</c> fails), and an ETag other than the current object's is 412. <c>*</c> matches any current object.
    /// </summary>
    private void CheckDeleteCondition(string key, string ifMatch)
    {
        var latest = Latest(key) ?? throw new S3Exception(S3ErrorCode.NoSuchKey, resource: "/" + Name + "/" + key);
        if (latest.Object is not { } current || (ifMatch != "*" && !ETags.AreEqual(ifMatch, current.ETag)))
        {
            throw new S3Exception(S3ErrorCode.PreconditionFailed);
        }
    }

    /// <summary>Call under <c>_gate</c>: stores <paramref name="obj"/> as the newest version of its key, as the bucket's versioning state says.</summary>
    private S3Object AddVersion(S3Object obj)
    {
        var versions = _state.Versions.GetValueOrDefault(obj.Key) ?? ImmutableList<ObjectVersion>.Empty;
        string? versionId = null;
        long replaced = 0;
        if (_versioning == BucketVersioning.Enabled)
        {
            versionId = NewVersionId(versions);
        }
        else
        {
            replaced = versions.Find(v => v.VersionId is null)?.Size ?? 0;
        }

        obj = obj with { VersionId = versionId };
        _budget.Reserve(obj.Size - replaced);
        if (versionId is null && versions.Find(v => v.VersionId is null) is { } nullVersion)
        {
            Retire(nullVersion);
            versions = versions.Remove(nullVersion);
        }

        Publish(obj.Key, versions.Insert(0, new ObjectVersion(obj.Key, versionId, obj.LastModified, obj, ++_sequence)));
        return obj;
    }

    /// <summary>Call under <c>_gate</c>: drops the <c>null</c> version (object or marker) and gives back its bytes.</summary>
    private ImmutableList<ObjectVersion> RemoveNullVersion(ImmutableList<ObjectVersion> versions)
    {
        var index = versions.FindIndex(v => v.VersionId is null);
        if (index < 0)
        {
            return versions;
        }

        _budget.Release(versions[index].Size);
        Retire(versions[index]);
        return versions.RemoveAt(index);
    }

    /// <summary>
    /// Call under <c>_gate</c>, before the <see cref="Publish"/> that drops <paramref name="version"/>: remembers where it stood,
    /// so a ListObjectVersions marker naming it (the usual "list a page, delete it, list the next" loop) still resumes in
    /// the right place. Kept only while the key has versions left, so it never outgrows the bucket's own history.
    /// </summary>
    private void Retire(ObjectVersion version)
    {
        var state = _state;
        var removed = state.Removed.GetValueOrDefault(version.Key) ?? ImmutableDictionary<string, long>.Empty;
        _state = state with { Removed = state.Removed.SetItem(version.Key, removed.SetItem(VersionIds.ToWire(version.VersionId), version.Sequence)) };
    }

    /// <summary>Call under <c>_gate</c>: a fresh id from the generator, checked the way upload ids are.</summary>
    private string NewVersionId(ImmutableList<ObjectVersion> existing)
    {
        var id = _versionIds();
        if (string.IsNullOrEmpty(id) || id == VersionIds.Null)
        {
            throw new InvalidOperationException($"VersionIdGenerator returned '{id}'. Version ids must be non-empty and must not be \"{VersionIds.Null}\".");
        }

        if (existing.Exists(v => v.VersionId == id))
        {
            throw new InvalidOperationException($"VersionIdGenerator returned '{id}', which a version of that key in bucket '{Name}' already uses. Version ids must be unique.");
        }

        return id;
    }

    /// <summary>Call under <c>_gate</c>: makes <paramref name="versions"/> the key's history and its head the current object, in one swap.</summary>
    private void Publish(string key, ImmutableList<ObjectVersion> versions)
    {
        var state = _state;
        if (versions.IsEmpty)
        {
            _state = new State(state.Objects.Remove(key), state.Versions.Remove(key), state.Removed.Remove(key));
            return;
        }

        var objects = versions[0].Object is { } current ? state.Objects.SetItem(key, current) : state.Objects.Remove(key);
        _state = state with { Objects = objects, Versions = state.Versions.SetItem(key, versions) };
    }

    internal ListObjectsV2Result ListObjectsV2(ListObjectsV2Query query)
    {
        var snapshot = _state.Objects;
        var maxKeys = Math.Clamp(query.MaxKeys, 0, 1000);

        // Keys strictly greater than this one are candidates.
        string? after = query.ContinuationToken is not null
            ? ContinuationTokens.Decode(query.ContinuationToken)
            : query.StartAfter;

        var contents = new List<S3Object>();
        var commonPrefixes = new List<string>();
        string? lastEmitted = null;
        var truncated = false;

        foreach (var (key, obj) in snapshot)
        {
            if (!key.StartsWith(query.Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            if (after is not null && string.CompareOrdinal(key, after) <= 0)
            {
                continue;
            }

            string? commonPrefix = null;
            if (!string.IsNullOrEmpty(query.Delimiter))
            {
                var idx = key.IndexOf(query.Delimiter, query.Prefix.Length, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    commonPrefix = key[..(idx + query.Delimiter.Length)];
                    if (commonPrefix == after || (commonPrefixes.Count > 0 && commonPrefixes[^1] == commonPrefix))
                    {
                        continue; // Already rolled up, on this page or as the previous page's marker.
                    }
                }
            }

            if (contents.Count + commonPrefixes.Count >= maxKeys)
            {
                truncated = true;
                break;
            }

            if (commonPrefix is not null)
            {
                commonPrefixes.Add(commonPrefix);
                lastEmitted = commonPrefix;
            }
            else
            {
                contents.Add(obj);
                lastEmitted = key;
            }
        }

        return new ListObjectsV2Result(
            contents,
            commonPrefixes,
            truncated,
            truncated && lastEmitted is not null ? ContinuationTokens.Encode(lastEmitted) : null,
            contents.Count + commonPrefixes.Count);
    }

    /// <summary>
    /// ListObjectVersions: keys in S3 order, each key's versions and delete markers newest first. <c>key-marker</c> alone
    /// resumes after every version of that key; with <c>version-id-marker</c> it resumes after that version, so the pair
    /// from a truncated page continues it without gaps or repeats, even when the page boundary falls inside one key and
    /// the marker version has been deleted since.
    /// </summary>
    internal ListVersionsResult ListObjectVersions(ListVersionsQuery query)
    {
        var state = _state;
        var snapshot = state.Versions;
        var maxKeys = Math.Clamp(query.MaxKeys, 0, 1000);
        var keyMarker = string.IsNullOrEmpty(query.KeyMarker) ? null : query.KeyMarker;
        long? resumeBelow = null;
        if (!string.IsNullOrEmpty(query.VersionIdMarker))
        {
            if (keyMarker is null)
            {
                throw new S3Exception(S3ErrorCode.InvalidArgument, "A version-id marker cannot be specified without a key marker.");
            }

            resumeBelow = MarkerSequence(state, keyMarker, query.VersionIdMarker);
        }

        var versions = new List<ListedVersion>();
        var commonPrefixes = new List<string>();
        string? nextKey = null;
        string? nextVersionId = null;
        var truncated = false;

        foreach (var (key, history) in snapshot)
        {
            if (!key.StartsWith(query.Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var cmp = keyMarker is null ? 1 : string.CompareOrdinal(key, keyMarker);
            if (cmp < 0 || (cmp == 0 && resumeBelow is null))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(query.Delimiter))
            {
                var idx = key.IndexOf(query.Delimiter, query.Prefix.Length, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    var commonPrefix = key[..(idx + query.Delimiter.Length)];
                    if (commonPrefix == keyMarker || (commonPrefixes.Count > 0 && commonPrefixes[^1] == commonPrefix))
                    {
                        continue; // Already rolled up, on this page or as the previous page's marker.
                    }

                    if (versions.Count + commonPrefixes.Count >= maxKeys)
                    {
                        truncated = true;
                        break;
                    }

                    commonPrefixes.Add(commonPrefix);
                    nextKey = commonPrefix;
                    nextVersionId = null;
                    continue;
                }
            }

            for (var i = 0; i < history.Count; i++)
            {
                var version = history[i];
                if (cmp == 0 && version.Sequence >= resumeBelow)
                {
                    continue; // listed on an earlier page
                }

                if (versions.Count + commonPrefixes.Count >= maxKeys)
                {
                    truncated = true;
                    break;
                }

                versions.Add(new ListedVersion(version, IsLatest: i == 0));
                nextKey = key;
                nextVersionId = VersionIds.ToWire(version.VersionId);
            }

            if (truncated)
            {
                break;
            }
        }

        return new ListVersionsResult(versions, commonPrefixes, truncated, truncated ? nextKey : null, truncated ? nextVersionId : null);
    }

    /// <summary>
    /// Where <c>version-id-marker</c> stands among the versions of <paramref name="key"/>: a version there now, or one removed
    /// since. An id the key does not know (its versions were all deleted and the key written again, say) counts as older
    /// than every version it has now, so the listing goes on with the next key; S3's versions written after the marker
    /// sort before it too.
    /// </summary>
    private static long MarkerSequence(State state, string key, string versionIdMarker)
    {
        var id = VersionIds.FromWire(versionIdMarker);
        if (state.Versions.TryGetValue(key, out var history) && history.Find(v => v.VersionId == id) is { } live)
        {
            return live.Sequence;
        }

        return state.Removed.GetValueOrDefault(key)?.GetValueOrDefault(VersionIds.ToWire(id)) is { } removed and > 0 ? removed : 0;
    }

    internal MultipartUpload CreateMultipartUpload(string key, ObjectAttributes attributes, ChecksumAlgorithm? checksumAlgorithm, string? checksumType)
    {
        ObjectLimits.Check(key, attributes);
        var uploadId = _uploadIds();
        if (string.IsNullOrEmpty(uploadId))
        {
            throw new InvalidOperationException("UploadIdGenerator returned a null or empty upload id.");
        }

        var upload = new MultipartUpload(uploadId, key, attributes, _clock.GetUtcNow(), checksumAlgorithm, checksumType);
        lock (_gate)
        {
            EnsureLive();
            if (!_uploads.TryAdd(uploadId, upload))
            {
                throw new InvalidOperationException($"UploadIdGenerator returned '{uploadId}', which an in-progress upload in bucket '{Name}' already uses. Upload ids must be unique.");
            }
        }

        return upload;
    }

    internal MultipartUpload GetUpload(string uploadId, string key)
    {
        if (!_uploads.TryGetValue(uploadId, out var upload) || upload.Key != key)
        {
            throw new S3Exception(S3ErrorCode.NoSuchUpload, resource: "/" + Name + "/" + key);
        }

        return upload;
    }

    internal UploadedPart UploadPart(MultipartUpload upload, int partNumber, byte[] data, ChecksumSet checksums)
    {
        if (partNumber is < 1 or > 10_000)
        {
            throw new S3Exception(S3ErrorCode.InvalidArgument, "Part number must be an integer between 1 and 10000, inclusive");
        }

        var md5 = ETags.RawMd5(data);
        var part = new UploadedPart(
            partNumber,
            data,
            md5,
            ETags.Quote(Convert.ToHexString(md5).ToLowerInvariant()),
            upload.ChecksumAlgorithm is { } algorithm && checksums[algorithm] is null && Checksums.CanCompute(algorithm)
                ? checksums.With(algorithm, Checksums.Compute(algorithm, data))
                : checksums,
            _clock.GetUtcNow());
        _budget.Reserve(data.Length);
        UploadedPart? replaced = null;
        upload.Parts.AddOrUpdate(
            partNumber,
            _ =>
            {
                replaced = null; // the add path can run after a failed update attempt: forget what that attempt saw
                return part;
            },
            (_, old) =>
            {
                replaced = old;
                return part;
            });
        if (replaced is not null)
        {
            _budget.Release(replaced.Data.Length);
        }

        if (!_uploads.ContainsKey(upload.UploadId) && upload.Parts.TryRemove(KeyValuePair.Create(partNumber, part)))
        {
            _budget.Release(data.Length); // the upload was aborted or completed meanwhile: this part is garbage
        }

        return part;
    }

    internal bool AbortUpload(string uploadId)
    {
        if (!_uploads.TryRemove(uploadId, out var upload))
        {
            return false;
        }

        ReleaseParts(upload);
        return true;
    }

    /// <summary>Drops every in-progress upload, as S3 does when the bucket is deleted.</summary>
    internal void AbortAllUploads()
    {
        foreach (var uploadId in _uploads.Keys)
        {
            AbortUpload(uploadId);
        }
    }

    /// <summary>Gives back each part's bytes exactly once, even if UploadPart races with Abort or Complete.</summary>
    private void ReleaseParts(MultipartUpload upload)
    {
        foreach (var entry in upload.Parts)
        {
            if (upload.Parts.TryRemove(entry))
            {
                _budget.Release(entry.Value.Data.Length);
            }
        }
    }

    /// <summary>
    /// In-progress uploads ordered by key, then upload id, as S3 lists them. Markers follow the same order,
    /// so a client can page through with the NextKeyMarker/NextUploadIdMarker pair.
    /// </summary>
    internal ListMultipartUploadsResult ListMultipartUploads(ListMultipartUploadsQuery query)
    {
        var maxUploads = Math.Clamp(query.MaxUploads, 0, 1000);
        var ordered = _uploads.Values
            .Where(u => u.Key.StartsWith(query.Prefix, StringComparison.Ordinal))
            .OrderBy(u => u.Key, StringComparer.Ordinal)
            .ThenBy(u => u.UploadId, StringComparer.Ordinal);

        var uploads = new List<MultipartUpload>();
        var commonPrefixes = new List<string>();
        var truncated = false;
        string? nextKey = null;
        string? nextUploadId = null;

        foreach (var upload in ordered)
        {
            if (query.KeyMarker is { Length: > 0 } keyMarker)
            {
                var cmp = string.CompareOrdinal(upload.Key, keyMarker);
                if (cmp < 0 || (cmp == 0 && (string.IsNullOrEmpty(query.UploadIdMarker) || string.CompareOrdinal(upload.UploadId, query.UploadIdMarker) <= 0)))
                {
                    continue;
                }
            }

            string? commonPrefix = null;
            if (!string.IsNullOrEmpty(query.Delimiter))
            {
                var idx = upload.Key.IndexOf(query.Delimiter, query.Prefix.Length, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    commonPrefix = upload.Key[..(idx + query.Delimiter.Length)];
                    if (commonPrefix == query.KeyMarker || (commonPrefixes.Count > 0 && commonPrefixes[^1] == commonPrefix))
                    {
                        continue; // Already rolled up, on this page or as the previous page's marker.
                    }
                }
            }

            if (uploads.Count + commonPrefixes.Count >= maxUploads)
            {
                truncated = true;
                break;
            }

            if (commonPrefix is not null)
            {
                commonPrefixes.Add(commonPrefix);
                nextKey = commonPrefix;
                nextUploadId = null;
            }
            else
            {
                uploads.Add(upload);
                nextKey = upload.Key;
                nextUploadId = upload.UploadId;
            }
        }

        return new ListMultipartUploadsResult(uploads, commonPrefixes, truncated, truncated ? nextKey : null, truncated ? nextUploadId : null);
    }

    /// <summary>
    /// Validates the client's part list against what was uploaded, assembles the object and publishes it atomically.
    /// </summary>
    internal S3Object CompleteMultipartUpload(MultipartUpload upload, IReadOnlyList<CompletedPart> parts, ChecksumSet declaredObjectChecksums, string? declaredChecksumType, WriteCondition condition = default)
    {
        condition.Validate();
        if (parts.Count == 0)
        {
            throw new S3Exception(S3ErrorCode.MalformedXML, "The XML you provided was not well-formed or did not validate against our published schema");
        }

        var uploaded = new List<UploadedPart>(parts.Count);
        for (var i = 0; i < parts.Count; i++)
        {
            var requested = parts[i];
            if (i > 0 && requested.PartNumber <= parts[i - 1].PartNumber)
            {
                throw new S3Exception(S3ErrorCode.InvalidPartOrder);
            }

            if (!upload.Parts.TryGetValue(requested.PartNumber, out var part) || !ETags.AreEqual(part.ETag, requested.ETag))
            {
                throw new S3Exception(S3ErrorCode.InvalidPart);
            }

            foreach (var (algorithm, value) in requested.Checksums.Entries())
            {
                if (part.Checksums[algorithm] is { } stored && !string.Equals(stored, value, StringComparison.Ordinal))
                {
                    throw new S3Exception(S3ErrorCode.InvalidPart, $"The {Checksums.AwsName(algorithm)} you specified for part {requested.PartNumber} did not match the part's checksum.");
                }
            }

            if (i < parts.Count - 1 && part.Data.Length < MinPartSize)
            {
                throw new S3Exception(S3ErrorCode.EntityTooSmall);
            }

            uploaded.Add(part);
        }

        var total = uploaded.Sum(p => (long)p.Data.Length);
        var data = new byte[total];
        var offset = 0;
        foreach (var part in uploaded)
        {
            part.Data.CopyTo(data, offset);
            offset += part.Data.Length;
        }

        var etag = ETags.ForMultipart(uploaded.Select(p => p.Md5).ToList());
        var (checksums, checksumType) = MultipartChecksums(upload, uploaded, data, declaredObjectChecksums, declaredChecksumType);

        var obj = new S3Object(upload.Key, data, etag, _clock.GetUtcNow(), upload.Attributes, checksums, checksumType);
        lock (_gate)
        {
            EnsureLive();
            condition.Check(Name, upload.Key, _state.Objects.GetValueOrDefault(upload.Key));
            obj = AddVersion(obj); // parts still count until released below: memory really holds both
        }

        if (_uploads.TryRemove(upload.UploadId, out _))
        {
            ReleaseParts(upload);
        }

        return obj;
    }

    private static (ChecksumSet Checksums, string? Type) MultipartChecksums(
        MultipartUpload upload,
        List<UploadedPart> parts,
        byte[] data,
        ChecksumSet declared,
        string? declaredType)
    {
        var algorithm = upload.ChecksumAlgorithm
            ?? declared.Entries().Select(e => (ChecksumAlgorithm?)e.Algorithm).FirstOrDefault()
            ?? parts[0].Checksums.Entries().Select(e => (ChecksumAlgorithm?)e.Algorithm).FirstOrDefault();

        if (algorithm is null || !Checksums.CanCompute(algorithm.Value))
        {
            // Nothing we can verify: keep a CRC32 of the full object so GetObject can still report one.
            return (new ChecksumSet(Crc32: Checksums.Compute(ChecksumAlgorithm.Crc32, data)), "FULL_OBJECT");
        }

        var type = declaredType ?? upload.ChecksumType
            ?? (declared[algorithm.Value] is { } d && d.Contains('-') ? "COMPOSITE" : null)
            ?? (parts.All(p => p.Checksums[algorithm.Value] is not null) ? "COMPOSITE" : "FULL_OBJECT");

        string computed;
        if (type == "COMPOSITE")
        {
            var partChecksums = parts.Select(p => p.Checksums[algorithm.Value]).ToList();
            if (partChecksums.Any(c => c is null))
            {
                throw new S3Exception(S3ErrorCode.InvalidPart, "Composite checksums require every part to carry a checksum.");
            }

            computed = Checksums.ComputeComposite(algorithm.Value, partChecksums!);
        }
        else
        {
            computed = Checksums.Compute(algorithm.Value, data);
        }

        if (declared[algorithm.Value] is { } expected && !string.Equals(expected, computed, StringComparison.Ordinal))
        {
            throw new S3Exception(S3ErrorCode.BadDigest, $"The {Checksums.AwsName(algorithm.Value)} you specified did not match the calculated checksum.");
        }

        return (ChecksumSet.Empty.With(algorithm.Value, computed), type);
    }

    /// <summary>
    /// Current objects (for reads and listings), every key's versions newest first, and the sequence numbers of versions
    /// removed from keys that still have versions (wire id to <see cref="ObjectVersion.Sequence"/>), swapped together.
    /// </summary>
    private sealed record State(
        ImmutableSortedDictionary<string, S3Object> Objects,
        ImmutableSortedDictionary<string, ImmutableList<ObjectVersion>> Versions,
        ImmutableDictionary<string, ImmutableDictionary<string, long>> Removed)
    {
        public static readonly State Empty = new(
            ImmutableSortedDictionary.Create<string, S3Object>(StringComparer.Ordinal),
            ImmutableSortedDictionary.Create<string, ImmutableList<ObjectVersion>>(StringComparer.Ordinal),
            ImmutableDictionary.Create<string, ImmutableDictionary<string, long>>(StringComparer.Ordinal));
    }
}
