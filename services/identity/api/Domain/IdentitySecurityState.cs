namespace TaskForge.Identity.Api.Domain;

// Authoritative credentials and rate windows, not a distributed cache.
public sealed class IdentityRateWindow
{
    public string Key { get; set; } = "";
    public int Count { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
}

public sealed class IdentityRecoveryRecord
{
    public string UserKey { get; set; } = "";
    public string Key { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset ExpiresAt { get; set; }
}
