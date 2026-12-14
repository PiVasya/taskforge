using System.Threading.Channels;
using System.Collections.Concurrent;

namespace TaskForge.Execution.Api.Services.Legacy;

// The job/result rows are the durable outbox. This bounded queue is only a
// prompt wakeup; overflow, process death and lost signals use the recovery scan.
internal sealed class CodeResultDeliverySignal
{
    private readonly ConcurrentDictionary<Guid, byte> pending = new();
    private readonly Channel<Guid> ready = Channel.CreateBounded<Guid>(new BoundedChannelOptions(512)
    {
        FullMode = BoundedChannelFullMode.Wait, SingleReader = true,
        SingleWriter = false, AllowSynchronousContinuations = false
    });

    internal bool Signal(Guid jobId)
    {
        if (jobId == Guid.Empty || !pending.TryAdd(jobId, 0)) return false;
        if (ready.Writer.TryWrite(jobId)) return true;
        pending.TryRemove(jobId, out _);
        return false;
    }
    internal IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => ready.Reader.ReadAllAsync(ct);
    internal void Complete(Guid jobId) => pending.TryRemove(jobId, out _);
}
