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

    [Theory]
    [InlineData("a.png", "attachment; filename=\"a.png\"; filename*=UTF-8''a.png")]
    [InlineData("x\".html\r\nSet-Cookie: a", "attachment; filename=\"x_.html__Set-Cookie_ a\"; filename*=UTF-8''x%22.html%0D%0ASet-Cookie%3A%20a")]
    [InlineData("vidéo.mp4", "attachment; filename=\"vid_o.mp4\"; filename*=UTF-8''vid%C3%A9o.mp4")]
    public void AFileName_CannotEndTheHeaderItIsIn(string fileName, string expected) =>
        Assert.Equal(expected, S3FileStore.ContentDisposition(fileName));
}
