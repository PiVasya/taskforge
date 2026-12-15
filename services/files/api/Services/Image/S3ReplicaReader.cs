using System.Diagnostics;
using System.Net;
using Amazon.S3;
using Amazon.S3.Model;

namespace TaskForge.Files.Api.Services.Image;

// Only downloads may fall back to a named peer. Authentication/authorization
// runs in the existing Files endpoint before this class is called. Uploads
// always use the local S3 client and the native filer sync handles replication.
internal sealed class S3ReplicaReader : IDisposable
{
    internal sealed record Peer(string Site, Func<GetObjectRequest, CancellationToken, Task<GetObjectResponse>> Read);

    private readonly Peer local;
    private readonly Peer[] peers;
    private readonly ILogger<S3ReplicaReader> log;
    private readonly List<IAmazonS3> owned = [];

    public S3ReplicaReader(IAmazonS3 localClient, IConfiguration cfg, ILogger<S3ReplicaReader> log)
    {
        this.log = log;
        var site = cfg["Cluster:SessionSite"] ?? "local";
        local = new(site, (request, ct) => localClient.GetObjectAsync(request, ct));
        var configured = cfg.GetSection("S3:ReplicaEndpoints").GetChildren().ToArray();
        if (configured.Length == 0)
        {
            peers = [];
            return;
        }
        // Only operator-supplied configuration, never a request-supplied host.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Peer>();
        foreach (var item in configured)
        {
            var name = item["Site"];
            var endpoint = item["Url"];
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name)
                || !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                || uri.Scheme != "http" || uri.Port != 8333 || uri.AbsolutePath != "/"
                || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("Invalid configured S3 replica endpoint");
            if (name == site) continue;
            var client = new AmazonS3Client(cfg["S3:AccessKey"]!, cfg["S3:SecretKey"]!, new AmazonS3Config
            {
                ServiceURL = endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = cfg["S3:Region"] ?? "us-east-1",
                UseHttp = true,
                MaxErrorRetry = 0
            });
            owned.Add(client);
            list.Add(new(name, (request, ct) => client.GetObjectAsync(request, ct)));
        }
        if (!seen.Contains(site))
            throw new InvalidOperationException("Files API has no configured local S3 replica");
        peers = list.ToArray();
    }

    // Test the production routing algorithm without provisioning S3 credentials.
    internal S3ReplicaReader(Peer local, Peer[] peers, ILogger<S3ReplicaReader> log)
    {
        this.local = local;
        this.peers = peers;
        this.log = log;
    }

    internal static bool IsMissing(AmazonS3Exception ex) =>
        ex.StatusCode == HttpStatusCode.NotFound && ex.ErrorCode != "NoSuchBucket";

    private static bool IsUnavailable(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException
            || ex is AmazonS3Exception s3 && ((int)s3.StatusCode == 0 || (int)s3.StatusCode >= 500
                || s3.ErrorCode == "NoSuchBucket" || s3.StatusCode == HttpStatusCode.RequestTimeout
                || (int)s3.StatusCode == 429));

    internal async Task<GetObjectResponse> ReadAsync(string bucket, string key, CancellationToken ct)
    {
        AmazonS3Exception? missing = null;
        Exception? unavailable = null;
        var request = new GetObjectRequest { BucketName = bucket, Key = key };
        var sw = Stopwatch.StartNew();
        try
        {
            var response = await local.Read(request, ct);
            log.LogInformation("TFSTORE read local={Site} fallback=false outcome=ok durationMs={Ms}", local.Site, sw.ElapsedMilliseconds);
            return response;
        }
        catch (AmazonS3Exception ex) when (IsMissing(ex))
        {
            missing = ex;
        }
        catch (Exception ex) when (IsUnavailable(ex, ct))
        {
            unavailable = ex;
        }

        foreach (var peer in peers)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var elapsed = Stopwatch.StartNew();
            try
            {
                var response = await peer.Read(new GetObjectRequest { BucketName = bucket, Key = key }, timeout.Token);
                log.LogInformation("TFSTORE read local={Site} peer={Peer} fallback=true outcome=ok durationMs={Ms}", local.Site, peer.Site, elapsed.ElapsedMilliseconds);
                return response;
            }
            catch (AmazonS3Exception ex) when (IsMissing(ex))
            {
                log.LogInformation("TFSTORE read local={Site} peer={Peer} fallback=true outcome=missing durationMs={Ms}", local.Site, peer.Site, elapsed.ElapsedMilliseconds);
            }
            catch (Exception ex) when (IsUnavailable(ex, ct) || ex is AmazonS3Exception)
            {
                // A failed remote check is not evidence that the object is absent.
                unavailable ??= ex;
                log.LogWarning("TFSTORE read local={Site} peer={Peer} fallback=true outcome=unavailable durationMs={Ms}", local.Site, peer.Site, elapsed.ElapsedMilliseconds);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (unavailable is not null)
            throw new IOException("File replica availability could not be established");
        throw (Exception?)missing ?? new InvalidOperationException("No file read result");
    }

    public void Dispose()
    {
        foreach (var client in owned) client.Dispose();
    }
}
