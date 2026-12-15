namespace TaskForge.Execution.Api.Domain;

public sealed class ExecutionInteractiveReservation
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Payload { get; set; } = "";
    public string TicketHash { get; set; } = "";
    public bool Active { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class ExecutionVerdictLease
{
    public Guid JobId { get; set; }
    public string Owner { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
