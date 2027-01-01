using Amazon.S3;
using Amazon.S3.Model;
using Bloop.Files;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;

namespace Bloop.AWS.S3;

// Files in one S3 bucket, reached through presigned addresses. The bucket stays private:
// an address is signed with the service's own credentials and works only for the one
// object, the one method and, for an upload, the one content type and length it was made
// for, since both are among the headers the signature covers. So is the header that makes
// S3 refuse a file where one is already stored, which whoever uploads has to send.
public sealed class S3FileStore(IAmazonS3 s3, string bucket, TimeProvider? timeProvider = null) : IFileStore
{
    public const int MaxKeysPerDelete = 1000;

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public string Bucket { get; } = bucket;

    public Uri UploadAddress(string key, string contentType, long size, TimeSpan validFor)
    {
        var request = new GetPreSignedUrlRequest
        {
            BucketName = Bucket,
            Key = key,
            Verb = HttpVerb.PUT,
            Protocol = Protocol.HTTPS,
            ContentType = contentType,
            Expires = _timeProvider.GetUtcNow().UtcDateTime + validFor,
        };
        request.Headers.ContentLength = size;
        // With this header S3 takes the file only if nothing is stored under the key yet.
        request.Headers[FileUploads.WriteOnceHeader] = FileUploads.WriteOnceValue;
        return new Uri(s3.GetPreSignedURL(request));
    }

    public Uri DownloadAddress(string key, string fileName, string contentType, TimeSpan validFor) => new(s3.GetPreSignedURL(
        new GetPreSignedUrlRequest
        {
            BucketName = Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Protocol = Protocol.HTTPS,
            Expires = _timeProvider.GetUtcNow().UtcDateTime + validFor,
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
                ContentType = contentType,
                ContentDisposition = ContentDisposition(fileName),
                ContentEncoding = "identity",
            },
        }));

    public async Task<StoredFile?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadata = await s3.GetObjectMetadataAsync(Bucket, key, cancellationToken);
            return new StoredFile(metadata.ContentLength, metadata.Headers.ContentType);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (AmazonS3Exception ex)
        {
            throw new FileStoreException($"The file store could not be asked about a file: {ex.Message}", ex);
        }
    }

    public async Task<byte[]?> ReadStartAsync(string key, int count, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        try
        {
            using var response = await s3.GetObjectAsync(
                new GetObjectRequest { BucketName = Bucket, Key = key, ByteRange = new ByteRange(0, count - 1) },
                cancellationToken);
            using var start = new MemoryStream();
            await response.ResponseStream.CopyToAsync(start, cancellationToken);
            return start.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        // A range that starts past the end: the file is there and has nothing in it.
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            return [];
        }
        catch (AmazonS3Exception ex)
        {
            throw new FileStoreException($"The file store could not read a file: {ex.Message}", ex);
        }
    }

    public async Task<IReadOnlyDictionary<string, string>?> TagsAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await s3.GetObjectTaggingAsync(
                new GetObjectTaggingRequest { BucketName = Bucket, Key = key }, cancellationToken);
            return (response.Tagging ?? []).ToDictionary(tag => tag.Key, tag => tag.Value);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (AmazonS3Exception ex)
        {
            throw new FileStoreException($"The file store could not be asked about a file's labels: {ex.Message}", ex);
        }
    }

    // Glacier Instant Retrieval: the same addresses fetch the file at once, and S3 charges
    // for each gigabyte fetched. The file is copied onto itself in the new class, which a
    // bucket that keeps no versions takes as a move. One already there is left alone, as
    // copying it again would start its minimum storage time afresh. The copy does not take
    // the file's labels with it: it is a file newly stored, and whatever scans the bucket
    // labels it again. Carrying them over would need the right to write labels, which
    // nothing that only moves files should have.
    public async Task<bool> MoveToColdAsync(string key, CancellationToken cancellationToken = default)
    {
        try
        {
            var metadata = await s3.GetObjectMetadataAsync(Bucket, key, cancellationToken);
            if (metadata.StorageClass == S3StorageClass.GlacierInstantRetrieval)
                return true;

            await s3.CopyObjectAsync(
                new CopyObjectRequest
                {
                    SourceBucket = Bucket,
                    SourceKey = key,
                    DestinationBucket = Bucket,
                    DestinationKey = key,
                    StorageClass = S3StorageClass.GlacierInstantRetrieval,
                    MetadataDirective = S3MetadataDirective.COPY,
                    TaggingDirective = TaggingDirective.REPLACE,
                },
                cancellationToken);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (AmazonS3Exception ex)
        {
            throw new FileStoreException($"The file store could not move a file to cold storage: {ex.Message}", ex);
        }
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> keys, CancellationToken cancellationToken = default)
    {
        foreach (var batch in keys.Chunk(MaxKeysPerDelete))
        {
            try
            {
                var response = await s3.DeleteObjectsAsync(
                    new DeleteObjectsRequest
                    {
                        BucketName = Bucket,
                        Quiet = true,
                        Objects = [.. batch.Select(key => new KeyVersion { Key = key })],
                    },
                    cancellationToken);

                if (response.DeleteErrors is { Count: > 0 } refused)
                    throw new FileStoreException($"The file store did not delete {refused.Count} files: {refused[0].Message}");
            }
            catch (AmazonS3Exception ex)
            {
                throw new FileStoreException($"The file store did not delete {batch.Length} files: {ex.Message}", ex);
            }
        }
    }

    // The name is the sender's own, so only what is safe inside a quoted header value is
    // kept, and the full name goes alongside in the encoded form browsers prefer.
    public static string ContentDisposition(string fileName)
    {
        var plain = new string([.. fileName.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or ' ' ? c : '_')]);
        return $"attachment; filename=\"{plain}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
    }
}

public static class S3FileStoreServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        // Keeps files in the bucket whose name bucket gives, read once, when the store is
        // first needed. A store the host registered first is kept.
        public IServiceCollection AddS3FileStore(Func<IServiceProvider, string> bucket)
        {
            services.TryAddSingleton<IAmazonS3>(_ => new AmazonS3Client());
            services.TryAddSingleton<IFileStore>(provider => new S3FileStore(
                provider.GetRequiredService<IAmazonS3>(), bucket(provider), provider.GetService<TimeProvider>()));
            return services;
        }

        // A second store beside the first, in a bucket of its own, asked for by name with
        // [FromKeyedServices(name)].
        public IServiceCollection AddS3FileStore(string name, Func<IServiceProvider, string> bucket)
        {
            services.TryAddSingleton<IAmazonS3>(_ => new AmazonS3Client());
            services.TryAddKeyedSingleton<IFileStore>(name, (provider, _) => new S3FileStore(
                provider.GetRequiredService<IAmazonS3>(), bucket(provider), provider.GetService<TimeProvider>()));
            return services;
        }
    }
}
