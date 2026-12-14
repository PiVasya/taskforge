using System.Text.Json.Nodes;
using TaskForge.Tasks.Api.Domain.Sql;
using Xunit;

namespace TaskForge.Tasks.Api.Tests;

public sealed class SqlProfileCompatibilityTests
{
    private const string HistoricalMySql8411 = "sha256:3466ba4a4828aa8d46fb7c3bc16b67b781c98413cf4ea0fac6feaa6e881faa26";
    private const string CpuV1MySql840 = "sha256:f7a8e140a7d6d1e6e0c99eeb0489c50a186ee4ac44ff55323a176529b9a43d33";
    private const string HistoricalClient = "sha256:8ff2e2234d00e2b4c6dd10af81f123a64d5647300f966032cd9b59abfef40615";
    private const string CurrentClient = "sha256:8cae952fe40c5f1bff545fab9ed8e524c909d4cc58eb2c41e6da1163414bbe2f";

    [Fact]
    public void ActualClusterProfiles_KeepHistoricalMySqlJobExecutableWithoutRewritingIdentity()
    {
        // Both actual profiles from the 2026-12-14 queued-job incident.
        var current = MySql("8.4.0", CpuV1MySql840, "3.3.20", CurrentClient);
        var published = MySql("8.4.11", HistoricalMySql8411, "3.3.19", HistoricalClient);
        var futurePatch = MySql("8.4.12", Digest('1'), "3.3.21", Digest('2'));
        var foreign = PostgreSql("18.6", "180006", Digest('3'));
        var publishedSettings = published.SettingsJson;
        var publishedFingerprint = SqlContentKeys.Profile(published);

        var candidates = SqlProfileCompatibility.CandidateQuery(
            new[] { current, published, futurePatch, foreign }.AsQueryable(), current).ToArray();
        var compatible = candidates.Where(x => SqlProfileCompatibility.IsCompatible(current, x)).ToArray();

        Assert.Contains(published, compatible);
        Assert.Contains(futurePatch, compatible);
        Assert.DoesNotContain(foreign, candidates);
        Assert.NotEqual(SqlContentKeys.Profile(current), publishedFingerprint);
        Assert.Equal(publishedFingerprint, SqlContentKeys.Profile(published));
        Assert.Equal(publishedSettings, published.SettingsJson);
    }

    [Theory]
    [InlineData("sqlMode", "ANSI")]
    [InlineData("collation", "utf8mb4_0900_ai_ci")]
    [InlineData("timezone", "+03:00")]
    [InlineData("encoding", "latin1")]
    [InlineData("unicodeVersion", "16.0.0")]
    [InlineData("implementation", "python-v1")]
    [InlineData("transactionMode", "manual")]
    [InlineData("executionSemanticsVersion", "sql-runtime-v3")]
    public void MySql_DifferentExecutionContractIsNotAnAlias(string field, string value)
    {
        var current = MySql("8.4.0", CpuV1MySql840, "3.3.20", CurrentClient);
        var other = MySql("8.4.11", HistoricalMySql8411, "3.3.19", HistoricalClient);
        Change(other, field, JsonValue.Create(value));
        Assert.False(SqlProfileCompatibility.IsCompatible(current, other));
    }

    [Fact]
    public void MySql_RejectsDifferentReleaseFamilyAndAdapter()
    {
        var current = MySql("8.4.0", CpuV1MySql840, "3.3.20", CurrentClient);
        var other = MySql("9.0.0", Digest('1'), "3.3.20", CurrentClient);
        Assert.False(SqlProfileCompatibility.IsCompatible(current, other));
        other.EngineVersion = "8.4.11";
        other.AdapterVersion = "2.0.0";
        Assert.False(SqlProfileCompatibility.IsCompatible(current, other));
        other.AdapterVersion = current.AdapterVersion;
        other.SettingsSchemaVersion = 2;
        Assert.False(SqlProfileCompatibility.IsCompatible(current, other));
    }

    [Fact]
    public void PostgreSql_PatchAndDistributorUpdatesDoNotBreakAliases()
    {
        var current = PostgreSql("18.6 (Debian 18.6-1.pgdg12+1)", "180006", Digest('1'));
        var historical = PostgreSql("18.1", "180001", Digest('2'));
        Change(historical, "clientLibraryVersion", JsonValue.Create("150015"));
        Change(historical, "clientRuntimeDigest", JsonValue.Create(Digest('3')));
        Assert.True(SqlProfileCompatibility.IsCompatible(current, historical));
        Assert.False(SqlProfileCompatibility.IsCompatible(current, PostgreSql("17.8", "170008", Digest('2'))));
        Change(historical, "serverVersionNum", JsonValue.Create("180099"));
        Assert.False(SqlProfileCompatibility.IsCompatible(current, historical));
    }

    [Fact]
    public void Sqlite_SameMinorReleaseButDifferentBinaryIsCompatibleOnlyWithSameCompileOptions()
    {
        var current = Sqlite("3.40.2", Digest('1'));
        var historical = Sqlite("3.40.1", Digest('2'));
        Change(historical, "compileOptions", new JsonArray(JsonValue.Create("THREADSAFE=1"), JsonValue.Create("ENABLE_FTS5")));
        Assert.True(SqlProfileCompatibility.IsCompatible(current, historical));
        Assert.False(SqlProfileCompatibility.IsCompatible(current, Sqlite("3.41.0", Digest('2'))));
        Change(historical, "compileOptions", new JsonArray(JsonValue.Create("THREADSAFE=0")));
        Assert.False(SqlProfileCompatibility.IsCompatible(current, historical));
    }

    [Fact]
    public void LegacySemanticsCompatibility_RemainsDirectional()
    {
        var current = MySql("8.4.0", CpuV1MySql840, "3.3.20", CurrentClient);
        var historical = MySql("8.4.11", HistoricalMySql8411, "3.3.19", HistoricalClient);
        Change(historical, "executionSemanticsVersion", JsonValue.Create("sql-runtime-v1"));
        Assert.True(SqlProfileCompatibility.IsCompatible(current, historical));
        Assert.False(SqlProfileCompatibility.IsCompatible(historical, current));
    }

    [Fact]
    public void LegacySqlite_RequiresTheHistoricalExecutorIdentity()
    {
        var current = Sqlite("3.40.2", Digest('1'));
        var historical = Sqlite("3.40.1", Digest('2'));
        var settings = JsonNode.Parse(historical.SettingsJson)!.AsObject();
        settings.Remove("executionSemanticsVersion");
        settings.Remove("unicodeVersion");
        settings.Remove("clientRuntimeDigest");
        settings["executorFingerprint"] = new string('2', 64);
        historical.SettingsJson = settings.ToJsonString();
        Assert.True(SqlProfileCompatibility.IsCompatible(current, historical));
        historical.RuntimeDigest = Digest('3');
        Assert.False(SqlProfileCompatibility.IsCompatible(current, historical));
    }

    private static void Change(SqlEngineProfile profile, string field, JsonNode? value)
    {
        var settings = JsonNode.Parse(profile.SettingsJson)!.AsObject();
        settings[field] = value;
        profile.SettingsJson = settings.ToJsonString();
    }

    private static string Digest(char c) => "sha256:" + new string(c, 64);

    private static SqlEngineProfile MySql(string version, string digest, string clientVersion, string clientDigest)
    {
        var profile = new SqlEngineProfile
        {
            Key = "mysql",
            Engine = "mysql",
            EngineVersion = version,
            RuntimeDigest = digest,
            AdapterVersion = "1.0.0",
            SettingsSchemaVersion = 1,
            SettingsJson = """
                {
                  "sqlMode":"STRICT_ALL_TABLES,ONLY_FULL_GROUP_BY,ERROR_FOR_DIVISION_BY_ZERO,NO_ZERO_DATE,NO_ZERO_IN_DATE,NO_ENGINE_SUBSTITUTION,NO_BACKSLASH_ESCAPES",
                  "encoding":"utf8mb4",
                  "timezone":"+00:00",
                  "collation":"utf8mb4_0900_as_cs",
                  "caseFolding":"unicode-default-v1",
                  "serverBuild":"MySQL Community Server - GPL",
                  "implementation":"go-native-v1",
                  "unicodeVersion":"15.0.0",
                  "storageStrategy":"logical-script-v1",
                  "transactionMode":"autocommit",
                  "identifierPolicy":"portable-lower-v1",
                  "lowerCaseTableNames":0,
                  "executionSemanticsVersion":"sql-runtime-v2"
                }
                """
        };
        Change(profile, "clientLibraryVersion", JsonValue.Create(clientVersion));
        Change(profile, "clientRuntimeDigest", JsonValue.Create(clientDigest));
        return profile;
    }

    private static SqlEngineProfile PostgreSql(string version, string number, string digest)
    {
        var profile = new SqlEngineProfile
        {
            Key = "postgresql",
            Engine = "postgresql",
            EngineVersion = version,
            RuntimeDigest = digest,
            AdapterVersion = "1.0.0",
            SettingsJson = """
                {"implementation":"go-native-v1","executionSemanticsVersion":"sql-runtime-v2",
                 "unicodeVersion":"15.0.0","clientLibraryVersion":"150018",
                 "encoding":"UTF8","timezone":"UTC","collation":"C","localeProvider":"libc",
                 "storageStrategy":"template-database-v1","transactionMode":"autocommit",
                 "identifierPolicy":"portable-lower-v1","caseFolding":"unicode-default-v1"}
                """
        };
        Change(profile, "serverVersionNum", JsonValue.Create(number));
        Change(profile, "serverBuild", JsonValue.Create("PostgreSQL " + version + " on x86_64-pc-linux-gnu, 64-bit"));
        Change(profile, "clientRuntimeDigest", JsonValue.Create(digest));
        return profile;
    }

    private static SqlEngineProfile Sqlite(string version, string digest)
    {
        var profile = new SqlEngineProfile
        {
            Key = "sqlite",
            Engine = "sqlite",
            EngineVersion = version,
            RuntimeDigest = digest,
            AdapterVersion = "1.0.0",
            SettingsJson = """
                {"implementation":"go-native-v1","executionSemanticsVersion":"sql-runtime-v2",
                 "unicodeVersion":"15.0.0","foreignKeys":true,"timezone":"UTC",
                 "storageStrategy":"immutable-file-v1","transactionMode":"autocommit",
                 "identifierPolicy":"portable-lower-v1","caseFolding":"unicode-default-v1",
                 "compileOptions":["ENABLE_FTS5","THREADSAFE=1"]}
                """
        };
        Change(profile, "clientLibraryVersion", JsonValue.Create(version));
        Change(profile, "clientRuntimeDigest", JsonValue.Create(digest));
        return profile;
    }
}
