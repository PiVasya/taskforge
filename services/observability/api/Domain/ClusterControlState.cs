namespace TaskForge.Observability.Api.Domain;

// One small authoritative configuration document. The revision is a DB
// concurrency token: every operator mutation and its audit commit together.
public sealed class ClusterControlState
{
    public int Id { get; set; } = 1;
    public long Revision { get; set; }
    public string? ControllerNodeId { get; set; }
    public string DnsMode { get; set; } = "Off";
    public string NodesJson { get; set; } = "[]";
    public DateTimeOffset ChangedAt { get; set; }
    public Guid ChangedBy { get; set; }
}

// Observations are separate from configuration, so the regular reports do not
// contend with the operator's configuration CAS or change its revision.
public sealed class ClusterNodeObservation
{
    public string NodeId { get; set; } = "";
    public long Version { get; set; }
    public long ConfigGeneration { get; set; }
    public string Health { get; set; } = "Unknown";
    public DateTimeOffset StableSince { get; set; }
    public DateTimeOffset ReportedAt { get; set; }
    public string ReportJson { get; set; } = "{}";
}

public sealed class ClusterControlAudit
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long Revision { get; set; }
    public Guid ActorId { get; set; }
    public string Action { get; set; } = "";
    public string? NodeId { get; set; }
    public string DetailsJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
}

// Each pgEdge-bound Observability API samples only its own local primary. Rows
// are keyed by physical node and replicate through the existing Observability DB;
// Node Agent never receives database credentials.
public sealed class ClusterDatabaseObservation
{
    public string NodeId { get; set; } = "";
    public long Version { get; set; }
    public DateTimeOffset ReportedAt { get; set; }
    public string ReportJson { get; set; } = "{}";
}
