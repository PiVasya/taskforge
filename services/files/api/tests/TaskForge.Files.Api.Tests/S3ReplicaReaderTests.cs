using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging.Abstractions;
using TaskForge.Files.Api.Services.Image;
using Xunit;

namespace TaskForge.Files.Api.Tests;

public sealed class S3ReplicaReaderTests
{
    private static AmazonS3Exception Missing() => new("missing") { StatusCode = HttpStatusCode.NotFound, ErrorCode = "NoSuchKey" };
    private static AmazonS3Exception Forbidden() => new("forbidden") { StatusCode = HttpStatusCode.Forbidden };
    private static S3ReplicaReader.Peer Peer(string site, List<string> visited, Exception? failure = null) =>
        new(site, (request, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            visited.Add(site);
            Assert.Equal("files", request.BucketName);
            Assert.Equal("public/image.png", request.Key);
            return failure is null ? Task.FromResult(new GetObjectResponse()) : Task.FromException<GetObjectResponse>(failure);
        });

    [Fact]
    public async Task LocalHitDoesNotContactAnyPeer()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited),
            [Peer("91", visited), Peer("fedora", visited)], NullLogger<S3ReplicaReader>.Instance);
        using var response = await reader.ReadAsync("files", "public/image.png", default);
        Assert.Equal(new[] { "176" }, visited);
    }

    [Fact]
    public async Task MissingLocalObjectCanBeReadFromPeer()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited, Missing()),
            [Peer("91", visited, Missing()), Peer("fedora", visited)], NullLogger<S3ReplicaReader>.Instance);
        using var response = await reader.ReadAsync("files", "public/image.png", default);
        Assert.Equal(new[] { "176", "91", "fedora" }, visited);
    }

    [Fact]
    public async Task LocalOutageCanUsePeer()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited, new IOException()),
            [Peer("91", visited)], NullLogger<S3ReplicaReader>.Instance);
        using var response = await reader.ReadAsync("files", "public/image.png", default);
        Assert.Equal(new[] { "176", "91" }, visited);
    }

    [Fact]
    public async Task AFailedPeerIsNotProofOfAbsence()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited, Missing()),
            [Peer("91", visited, new IOException()), Peer("fedora", visited, Missing())], NullLogger<S3ReplicaReader>.Instance);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadAsync("files", "public/image.png", default));
        Assert.Equal(new[] { "176", "91", "fedora" }, visited);
    }

    [Fact]
    public async Task AllMissingReturnsNotFound()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited, Missing()),
            [Peer("91", visited, Missing()), Peer("fedora", visited, Missing())], NullLogger<S3ReplicaReader>.Instance);
        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => reader.ReadAsync("files", "public/image.png", default));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Equal(new[] { "176", "91", "fedora" }, visited);
    }

    [Fact]
    public async Task AuthorizationFailureIsNotRetriedElsewhere()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited, Forbidden()),
            [Peer("91", visited)], NullLogger<S3ReplicaReader>.Instance);
        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => reader.ReadAsync("files", "public/image.png", default));
        Assert.Equal(HttpStatusCode.Forbidden, ex.StatusCode);
        Assert.Equal(new[] { "176" }, visited);
    }

    [Fact]
    public async Task CancellationDoesNotTriggerFallback()
    {
        List<string> visited = [];
        using var reader = new S3ReplicaReader(Peer("176", visited),
            [Peer("91", visited)], NullLogger<S3ReplicaReader>.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync("files", "public/image.png", new CancellationToken(true)));
        Assert.Empty(visited);
    }
}
