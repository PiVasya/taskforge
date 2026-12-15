using System.Threading.Channels;
using TaskForge.Observability.Api.Data;
using TaskForge.Observability.Api.Domain;

namespace TaskForge.Observability.Api.Services.Activity;

// Best-effort browser telemetry, not an audit, authorization or durable event queue.
// A full queue is explicitly rejected; the worker never holds a request open.
internal sealed class PageViewQueue(IServiceScopeFactory scopes, ILogger<PageViewQueue> logger) : BackgroundService
{
    private readonly Channel<PageView> pending = Channel.CreateBounded<PageView>(new BoundedChannelOptions(2048)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });

    internal bool TryEnqueue(PageView view) => pending.Writer.TryWrite(view);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<PageView>(32);
        while (await pending.Reader.WaitToReadAsync(stoppingToken))
        {
            batch.Clear();
            while (batch.Count < 32 && pending.Reader.TryRead(out var view)) batch.Add(view);
            if (batch.Count == 0) continue;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ObservabilityDbContext>();
                db.PageViews.AddRange(batch);
                await db.SaveChangesAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // No retry after an ambiguous commit; avoid duplicates and log no event payloads.
                logger.LogWarning("Page-view batch not confirmed; count={Count}, failure={Failure}", batch.Count, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        pending.Writer.TryComplete();
        try
        {
            if (ExecuteTask is not null) await ExecuteTask.WaitAsync(cancellationToken);
        }
        finally
        {
            await base.StopAsync(cancellationToken);
        }
    }
}
