using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace TaskForge.Cluster;

// The current TaskForge hubs use group sends. Keep membership and clients local;
// deliver the same group notification on other live instances through RabbitMQ.
internal sealed class NodeHubLifetimeManager<THub> : DefaultHubLifetimeManager<THub> where THub : Hub
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private sealed record GroupEvent(string Group, string Method, JsonElement[] Args);
    private readonly NodeEventFanout fanout;
    private readonly string topic = "hub:" + typeof(THub).FullName;

    public NodeHubLifetimeManager(ILogger<DefaultHubLifetimeManager<THub>> logger, NodeEventFanout fanout) : base(logger)
    {
        this.fanout = fanout;
        fanout.Register(topic, async data =>
        {
            var msg = data.Deserialize<GroupEvent>();
            if (msg is not null) await base.SendGroupAsync(msg.Group, msg.Method, msg.Args.Cast<object?>().ToArray());
        });
    }

    public override async Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        await base.SendGroupAsync(groupName, methodName, args, cancellationToken);
        fanout.Publish(topic, new GroupEvent(groupName, methodName, args.Select(a => JsonSerializer.SerializeToElement(a, Wire)).ToArray()));
    }
}
