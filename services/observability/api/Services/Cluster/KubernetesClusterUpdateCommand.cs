using TaskForge.Observability.Api.Services.Cluster;

internal static class KubernetesClusterUpdateCommand
{
    internal static async Task RunAsync()
    {
        var updateId = Environment.GetEnvironmentVariable("TASKFORGE_UPDATE_ID") ?? string.Empty;
        var jobName = Environment.GetEnvironmentVariable("TASKFORGE_UPDATE_JOB") ?? string.Empty;
        var encoded = Environment.GetEnvironmentVariable("TASKFORGE_RELEASE_MANIFEST_B64") ?? string.Empty;
        if (encoded.Length is 0 or > 96 * 1024 || updateId.Length != 32 || jobName.Length is 0 or > 63)
            throw new InvalidOperationException("Cluster update Job input is invalid.");

        string manifest;
        try { manifest = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded)); }
        catch (FormatException ex) { throw new InvalidOperationException("Cluster update manifest encoding is invalid.", ex); }

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHttpClient(KubernetesClusterService.ClientName, client =>
        {
            client.BaseAddress = new Uri("https://kubernetes.default.svc/");
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(KubernetesClusterService.CreateHandler);
        builder.Services.AddSingleton<KubernetesClusterService>();
        using var host = builder.Build();
        var updater = host.Services.GetRequiredService<KubernetesClusterService>();
        await updater.ExecuteReleaseUpdateAsync(manifest, updateId, jobName, CancellationToken.None);
    }
}
