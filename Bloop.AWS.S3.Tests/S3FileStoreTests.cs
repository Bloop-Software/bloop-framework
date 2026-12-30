using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Bloop.AWS.S3;
using System.Web;
using Xunit;

namespace Bloop.AWS.S3.Tests;

// Addresses are signed on this machine, so none of this reaches AWS.
public class S3FileStoreTests
{
    private static readonly S3FileStore Store = new(
        new AmazonS3Client(new BasicAWSCredentials("AKIAEXAMPLE", "secret"), RegionEndpoint.EUWest1), "files-bucket");

    [Fact]
    public void AnUploadAddress_IsForThatObject_ThatContentTypeAndSize_AndThatLong()
    {
        var address = Store.UploadAddress("support/abc", "video/mp4", 2048, TimeSpan.FromMinutes(15));
        var query = HttpUtility.ParseQueryString(address.Query);

        Assert.Equal("https", address.Scheme);
        Assert.Equal("files-bucket.s3.eu-west-1.amazonaws.com", address.Host);
        Assert.Equal("/support/abc", address.AbsolutePath);
        Assert.Equal("900", query["X-Amz-Expires"]);
        Assert.Contains("content-type", query["X-Amz-SignedHeaders"]!.Split(';'));
        Assert.Contains("content-length", query["X-Amz-SignedHeaders"]!.Split(';'));
        Assert.Contains("if-none-match", query["X-Amz-SignedHeaders"]!.Split(';'));
        Assert.NotEmpty(query["X-Amz-Signature"]!);
    }

    [Fact]
    public void ADownloadAddress_AlwaysDownloads_UnderTheNameAndTypeGiven()
    {
        var address = Store.DownloadAddress("support/abc", "screen shot.png", "image/png", TimeSpan.FromMinutes(10));
        var query = HttpUtility.ParseQueryString(address.Query);

        Assert.Equal("/support/abc", address.AbsolutePath);
        Assert.Equal("600", query["X-Amz-Expires"]);
        Assert.Equal("image/png", query["response-content-type"]);
        Assert.StartsWith("attachment; filename=\"screen shot.png\"", query["response-content-disposition"]);
        // Whatever encoding the uploader stored the file under, it is handed back as it is.
        Assert.Equal("identity", query["response-content-encoding"]);
    }

    // Against a stand-in for S3, where BLOOP_TEST_S3 holds the address of one that takes
    // any keys; reported as skipped without it.
    [Fact]
    public async Task TheStartOfAFile_AndItsLabels_AreReadBack_AndAMissingFileHasNeither()
    {
        var endpoint = Environment.GetEnvironmentVariable("BLOOP_TEST_S3");
        Assert.SkipWhen(string.IsNullOrEmpty(endpoint), "BLOOP_TEST_S3 is not set");

        var cancellation = TestContext.Current.CancellationToken;
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials("test", "test"),
            new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        var bucket = $"bloop-test-{Guid.NewGuid():N}";
        await s3.PutBucketAsync(new Amazon.S3.Model.PutBucketRequest { BucketName = bucket, UseClientRegion = false }, cancellation);
        try
        {
            var store = new S3FileStore(s3, bucket);
            await s3.PutObjectAsync(
                new Amazon.S3.Model.PutObjectRequest { BucketName = bucket, Key = "sites/a/one", ContentBody = "%PDF-1.7 and the rest of it" },
                cancellation);
            await s3.PutObjectAsync(
                new Amazon.S3.Model.PutObjectRequest { BucketName = bucket, Key = "sites/a/empty", ContentBody = "" }, cancellation);

            Assert.Equal("%PDF-1.7", System.Text.Encoding.ASCII.GetString((await store.ReadStartAsync("sites/a/one", 8, cancellation))!));
            Assert.Equal(27, (await store.ReadStartAsync("sites/a/one", 4096, cancellation))!.Length);
            Assert.Empty((await store.ReadStartAsync("sites/a/empty", 4096, cancellation))!);
            Assert.Null(await store.ReadStartAsync("sites/a/missing", 8, cancellation));

            Assert.Empty((await store.TagsAsync("sites/a/one", cancellation))!);
            await s3.PutObjectTaggingAsync(
                new Amazon.S3.Model.PutObjectTaggingRequest
                {
                    BucketName = bucket,
                    Key = "sites/a/one",
                    Tagging = new Amazon.S3.Model.Tagging
                    {
                        TagSet = [new Amazon.S3.Model.Tag { Key = "GuardDutyMalwareScanStatus", Value = "NO_THREATS_FOUND" }],
                    },
                },
                cancellation);
            Assert.Equal("NO_THREATS_FOUND", (await store.TagsAsync("sites/a/one", cancellation))!["GuardDutyMalwareScanStatus"]);
            Assert.Null(await store.TagsAsync("sites/a/missing", cancellation));

            Assert.True(await store.MoveToColdAsync("sites/a/one", cancellation));
            Assert.Equal(27, (await store.FindAsync("sites/a/one", cancellation))!.Size);
            Assert.Empty((await store.TagsAsync("sites/a/one", cancellation))!);
            Assert.True(await store.MoveToColdAsync("sites/a/one", cancellation));
            Assert.False(await store.MoveToColdAsync("sites/a/missing", cancellation));
        }
        finally
        {
            await RemoveAsync(s3, bucket);
        }
    }

    // Against the same stand-in. The address is signed for HTTPS, which a stand-in on
    // plain HTTP does not speak; the scheme is not among what the signature covers.
    [Fact]
    public async Task AnUploadAddress_TakesOneFile_AndRefusesASecond()
    {
        var endpoint = Environment.GetEnvironmentVariable("BLOOP_TEST_S3");
        Assert.SkipWhen(string.IsNullOrEmpty(endpoint), "BLOOP_TEST_S3 is not set");

        var cancellation = TestContext.Current.CancellationToken;
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials("test", "test"),
            new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        var bucket = $"bloop-test-{Guid.NewGuid():N}";
        await s3.PutBucketAsync(new Amazon.S3.Model.PutBucketRequest { BucketName = bucket, UseClientRegion = false }, cancellation);
        try
        {
            var store = new S3FileStore(s3, bucket);
            var address = new UriBuilder(store.UploadAddress("sites/a/one", "text/plain", 5, TimeSpan.FromMinutes(2)))
            {
                Scheme = new Uri(endpoint!).Scheme,
            }.Uri;
            using var http = new HttpClient();

            async Task<System.Net.HttpStatusCode> SendAsync(string body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, address) { Content = new StringContent(body) };
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
                request.Headers.TryAddWithoutValidation(Bloop.Files.FileUploads.WriteOnceHeader, Bloop.Files.FileUploads.WriteOnceValue);
                using var response = await http.SendAsync(request, cancellation);
                return response.StatusCode;
            }

            Assert.Equal(System.Net.HttpStatusCode.OK, await SendAsync("first"));
            Assert.Equal(System.Net.HttpStatusCode.PreconditionFailed, await SendAsync("again"));
            Assert.Equal("first", System.Text.Encoding.ASCII.GetString((await store.ReadStartAsync("sites/a/one", 16, cancellation))!));
        }
        finally
        {
            await RemoveAsync(s3, bucket);
        }
    }

    private static async Task RemoveAsync(AmazonS3Client s3, string bucket)
    {
        foreach (var key in new[] { "sites/a/one", "sites/a/empty" })
            await s3.DeleteObjectAsync(bucket, key);
        await s3.DeleteBucketAsync(bucket);
    }

    [Theory]
    [InlineData("a.png", "attachment; filename=\"a.png\"; filename*=UTF-8''a.png")]
    [InlineData("x\".html\r\nSet-Cookie: a", "attachment; filename=\"x_.html__Set-Cookie_ a\"; filename*=UTF-8''x%22.html%0D%0ASet-Cookie%3A%20a")]
    [InlineData("vidéo.mp4", "attachment; filename=\"vid_o.mp4\"; filename*=UTF-8''vid%C3%A9o.mp4")]
    public void AFileName_CannotEndTheHeaderItIsIn(string fileName, string expected) =>
        Assert.Equal(expected, S3FileStore.ContentDisposition(fileName));
}
