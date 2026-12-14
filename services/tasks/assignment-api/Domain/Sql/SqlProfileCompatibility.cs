using System.Text.Json.Nodes;
using TaskForge.Sql;

namespace TaskForge.Tasks.Api.Domain.Sql;

/// <summary>
/// Compares SQL execution contracts, not binary build identity. Exact profiles remain
/// immutable for audit, expected artifacts and queue targets. Compatible release-family
/// updates may serve historical profiles without requiring a new task publication.
/// </summary>
public static class SqlProfileCompatibility
{
    public const string CurrentExecutionSemanticsVersion = "sql-runtime-v2";
    // Historical go-native-v1 profiles predate the explicit field, but they belong
    // permanently to v1. Do not point this at CurrentExecutionSemanticsVersion when
    // a future runtime bumps again.
    private const string LegacyGoExecutionSemanticsVersion = "sql-runtime-v1";
    private const string GoImplementation = "go-native-v1";

    internal static IQueryable<SqlEngineProfile> CandidateQuery(IQueryable<SqlEngineProfile> profiles, SqlEngineProfile current)
        => profiles.Where(x => x.Key == current.Key
            && x.Engine == current.Engine
            && x.AdapterVersion == current.AdapterVersion
            && x.SettingsSchemaVersion == current.SettingsSchemaVersion);

    public static bool IsCompatible(SqlEngineProfile current, SqlEngineProfile candidate)
    {
        if (!string.Equals(current.Key, candidate.Key, StringComparison.Ordinal)
            || !string.Equals(current.Engine, candidate.Engine, StringComparison.Ordinal)
            || !TryEngineVersion(current, out var currentVersion)
            || !TryEngineVersion(candidate, out var candidateVersion)
            || !EngineVersionsCompatible(current.Engine, currentVersion, candidateVersion)
            || !string.Equals(current.AdapterVersion, candidate.AdapterVersion, StringComparison.Ordinal)
            || current.SettingsSchemaVersion != candidate.SettingsSchemaVersion)
            return false;

        if (!TryNormalize(current, currentVersion, out var left)
            || !TryNormalize(candidate, candidateVersion, out var right))
            return false;

        if (!string.Equals(left.SemanticsVersion, right.SemanticsVersion, StringComparison.Ordinal))
        {
            // sql-runtime-v2 is a strict backwards-compatible superset of v1: it adds
            // bounded CREATE/DROP DATABASE lifecycle handling without changing existing
            // statement behavior. A v2 worker may therefore advertise audited v1 profiles
            // as aliases, but a v1 worker must never claim a v2 assignment. Compatibility
            // is intentionally directional because the first argument is the current worker.
            if (!string.Equals(left.SemanticsVersion, CurrentExecutionSemanticsVersion, StringComparison.Ordinal)
                || !string.Equals(right.SemanticsVersion, LegacyGoExecutionSemanticsVersion, StringComparison.Ordinal))
                return false;
            right.Settings["executionSemanticsVersion"] = left.SemanticsVersion;
        }

        // A known legacy SQLite profile stored its executor fingerprint instead of an
        // engine digest. Retain the legacy identity check; modern binary digests are
        // provenance, not compatibility keys.
        if (current.Engine == "sqlite"
            && ((left.Legacy && !LegacySqliteDigestMatches(current, left.LegacyExecutorFingerprint))
                || (right.Legacy && !LegacySqliteDigestMatches(candidate, right.LegacyExecutorFingerprint))))
            return false;

        // Old Go profiles did not describe the Unicode data version. Keep the existing
        // historical bridge; two explicit profiles still require the same Unicode version.
        if (left.Legacy || right.Legacy)
        {
            left.Settings.Remove("unicodeVersion");
            right.Settings.Remove("unicodeVersion");
        }

        return string.Equals(
            SqlContentKeys.Hash("engine-compatibility-settings/1", left.Settings),
            SqlContentKeys.Hash("engine-compatibility-settings/1", right.Settings),
            StringComparison.Ordinal);
    }

    private static bool TryEngineVersion(SqlEngineProfile profile, out Version version)
    {
        version = null!;
        // PostgreSQL SHOW server_version can include a distributor suffix, e.g.
        // "18.6 (Debian 18.6-1.pgdg12+1)". MySQL and SQLite expose numeric releases.
        var release = profile.Engine == "postgresql"
            ? profile.EngineVersion.Split(' ', 2)[0]
            : profile.EngineVersion;
        if (!Version.TryParse(release, out var parsed) || parsed.Revision != -1)
            return false;
        var supported = profile.Engine switch
        {
            "mysql" => parsed.Major == 8 && parsed.Minor == 4 && parsed.Build >= 0,
            "postgresql" => parsed.Major >= 10 && parsed.Build == -1 && parsed.Minor < 10000,
            "sqlite" => parsed.Major == 3 && parsed.Build >= 0,
            _ => false
        };
        if (!supported) return false;
        version = parsed;
        return true;
    }

    private static bool EngineVersionsCompatible(string engine, Version left, Version right)
        => left.Major == right.Major
            && (engine == "postgresql" || left.Minor == right.Minor);

    private static bool LegacySqliteDigestMatches(SqlEngineProfile profile, string? executorFingerprint)
        => SqlWire.IsHash(executorFingerprint)
            && string.Equals(profile.RuntimeDigest, "sha256:" + executorFingerprint, StringComparison.Ordinal);

    private static bool TryNormalize(SqlEngineProfile profile, Version engineVersion, out Normalized normalized)
    {
        normalized = null!;
        JsonObject settings;
        try
        {
            if (JsonNode.Parse(profile.SettingsJson) is not JsonObject parsed) return false;
            settings = parsed;
        }
        catch
        {
            return false;
        }

        var implementation = StringValue(settings, "implementation");
        if (!string.Equals(implementation, GoImplementation, StringComparison.Ordinal)) return false;
        var executor = StringValue(settings, "executorFingerprint");
        var semantics = StringValue(settings, "executionSemanticsVersion");
        var legacy = string.IsNullOrWhiteSpace(semantics)
            && string.Equals(implementation, GoImplementation, StringComparison.Ordinal)
            && SqlWire.IsHash(executor);

        if (legacy)
        {
            semantics = LegacyGoExecutionSemanticsVersion;
            settings["executionSemanticsVersion"] = semantics;
        }
        else if (semantics is not (CurrentExecutionSemanticsVersion or LegacyGoExecutionSemanticsVersion))
        {
            return false;
        }

        settings.Remove("executorFingerprint");

        if (settings["clientLibraries"] is JsonObject libraries)
        {
            if (settings.ContainsKey("clientLibraryVersion")) return false;
            var key = profile.Engine switch
            {
                "postgresql" => "libpq",
                "mysql" => "mariadbConnectorC",
                "sqlite" => "sqlite",
                _ => string.Empty
            };
            var version = StringValue(libraries, key);
            if (string.IsNullOrWhiteSpace(version)) return false;
            settings.Remove("clientLibraries");
            settings["clientLibraryVersion"] = version;
        }

        // The worker verifies its real client and engine when registering. Client
        // binary/version changes are recorded in the immutable profile, but are no
        // longer a reason to strand jobs with the same execution contract.
        settings.Remove("clientLibraryVersion");
        settings.Remove("clientRuntimeDigest");

        if (profile.Engine == "postgresql")
        {
            // These are two redundant representations of the engine release and
            // distributor/compiler build, not independent SQL settings. Only discard
            // them for a well-formed PostgreSQL release with consistent metadata.
            var banner = StringValue(settings, "serverBuild");
            var number = StringValue(settings, "serverVersionNum");
            if (banner is null || !banner.StartsWith("PostgreSQL ", StringComparison.Ordinal)
                || !Version.TryParse(banner["PostgreSQL ".Length..].Split(' ', 2)[0], out var bannerVersion)
                || !engineVersion.Equals(bannerVersion)
                || !int.TryParse(number, out var serverVersionNum)
                || serverVersionNum != (long)engineVersion.Major * 10000 + engineVersion.Minor)
                return false;
            settings.Remove("serverBuild");
            settings.Remove("serverVersionNum");
        }

        if (settings["compileOptions"] is JsonArray options)
        {
            var sorted = new List<string>(options.Count);
            foreach (var item in options)
            {
                if (item is not JsonValue value || !value.TryGetValue<string>(out var text)) return false;
                sorted.Add(text);
            }
            sorted.Sort(StringComparer.Ordinal);
            var replacement = new JsonArray();
            foreach (var option in sorted) replacement.Add(option);
            settings["compileOptions"] = replacement;
        }

        normalized = new Normalized(settings, legacy, executor, semantics!);
        return true;
    }

    private static string? StringValue(JsonObject source, string key)
        => source[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private sealed record Normalized(JsonObject Settings, bool Legacy, string? LegacyExecutorFingerprint,
        string SemanticsVersion);
}
