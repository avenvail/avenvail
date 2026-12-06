using System.Net.Http.Headers;
using Avenvail.Plugins.S3;

namespace Avenvail.Tests;

public sealed class S3SignerTests
{
    private static S3Connection.Settings Settings(string endpoint, string bucket = "photos", string? region = null, S3AddressStyle style = S3AddressStyle.Auto) =>
        new(endpoint, bucket, "AKID", "secret", Region: region, AddressStyle: style);

    [Fact]
    public void Signs_the_AWS_documentation_example()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://examplebucket.s3.amazonaws.com/test.txt");
        request.Headers.Range = new RangeHeaderValue(0, 9);
        S3Signer.Sign(request, "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "us-east-1",
            new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero), S3Signer.EmptyPayload);

        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41",
            request.Headers.GetValues("Authorization").Single());
        Assert.Equal("20130524T000000Z", request.Headers.GetValues("x-amz-date").Single());
    }

    [Fact]
    public void Signs_keys_with_reserved_characters_the_way_S3_reads_them()
    {
        var settings = Settings("http://127.0.0.1:9000", style: S3AddressStyle.Path);
        var key = "Screenshots/shot (2) [final]!.png";
        using var a = new HttpRequestMessage(HttpMethod.Put, new Uri(S3Connection.BucketUri(settings), string.Join('/', key.Split('/').Select(S3Signer.Escape))));
        using var b = new HttpRequestMessage(HttpMethod.Put, "http://127.0.0.1:9000/photos/Screenshots/shot%20%282%29%20%5Bfinal%5D%21.png");
        var now = DateTimeOffset.UnixEpoch;
        S3Signer.Sign(a, "AKID", "secret", "us-east-1", now, S3Signer.UnsignedPayload);
        S3Signer.Sign(b, "AKID", "secret", "us-east-1", now, S3Signer.UnsignedPayload);
        Assert.Equal(b.Headers.GetValues("Authorization").Single(), a.Headers.GetValues("Authorization").Single());
        Assert.Contains("%28", a.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://s3.eu-west-2.amazonaws.com", null, "eu-west-2")]
    [InlineData("https://s3.dualstack.ap-southeast-2.amazonaws.com", null, "ap-southeast-2")]
    [InlineData("https://s3.us-west-004.backblazeb2.com", null, "us-west-004")]
    [InlineData("https://s3.eu-central-1.wasabisys.com", null, "eu-central-1")]
    [InlineData("https://0123abc.r2.cloudflarestorage.com", null, "auto")]
    [InlineData("https://0123abc.eu.r2.cloudflarestorage.com", null, "auto")]
    [InlineData("http://minio:9000", null, "us-east-1")]
    [InlineData("http://minio:9000", "garage", "garage")]
    public void Works_out_the_region_from_the_endpoint(string endpoint, string? region, string expected) =>
        Assert.Equal(expected, S3Connection.RegionOf(Settings(endpoint, region: region)));

    [Theory]
    [InlineData("https://s3.us-east-1.amazonaws.com", "photos", S3AddressStyle.Auto, "https://photos.s3.us-east-1.amazonaws.com/")]
    [InlineData("https://s3.us-east-1.amazonaws.com", "my.photos", S3AddressStyle.Auto, "https://s3.us-east-1.amazonaws.com/my.photos/")]
    [InlineData("https://acct.r2.cloudflarestorage.com", "photos", S3AddressStyle.Auto, "https://acct.r2.cloudflarestorage.com/photos/")]
    [InlineData("https://acct.r2.cloudflarestorage.com/photos", "photos", S3AddressStyle.Auto, "https://acct.r2.cloudflarestorage.com/photos/")]
    [InlineData("http://minio:9000/", "photos", S3AddressStyle.VirtualHosted, "http://photos.minio:9000/")]
    [InlineData("https://s3.us-east-1.amazonaws.com", "photos", S3AddressStyle.Path, "https://s3.us-east-1.amazonaws.com/photos/")]
    public void Puts_the_bucket_in_the_host_or_the_path(string endpoint, string bucket, S3AddressStyle style, string expected) =>
        Assert.Equal(expected, S3Connection.BucketUri(Settings(endpoint, bucket, style: style)).AbsoluteUri);
}
