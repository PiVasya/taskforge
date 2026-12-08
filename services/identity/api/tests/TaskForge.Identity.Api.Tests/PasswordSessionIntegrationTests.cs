using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using StackExchange.Redis;
using TaskForge.Identity.Api.Data;
using TaskForge.Identity.Api.Domain;
using TaskForge.Identity.Api.Endpoints;
using TaskForge.Identity.Api.Services.Access;
using TaskForge.Identity.Api.Services.Security;
using TaskForge.Identity.Api.Services.Telemetry;
using TaskForge.Security.Tests;
using TaskForge.Testing;
using Xunit;

namespace TaskForge.Identity.Api.Tests;

// Real HTTP endpoints + Redis Lua + PostgreSQL row locks. Only outbound code
// delivery is captured locally; no Telegram account or service is contacted.
public sealed class PasswordSessionIntegrationTests
{
    private const string OriginalPassword = "original-test-password";
    private const string ChangedPassword = "changed-test-password";

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task RecoveryWritesPasswordAndRevokesEveryDeviceAcrossReplicas()
    {
        await using var test = await Scenario.StartAsync();
        var first = await test.LoginAsync(test.A, OriginalPassword);
        var second = await test.LoginAsync(test.B, OriginalPassword);
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.B, first));
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.A, second));
        var grant = await test.RecoveryGrantAsync();

        using (var shortPassword = await test.SendAsync(test.A, "/api/auth/password-recovery/reset", new { newPassword = "1234567" }, grant))
            Assert.Equal(HttpStatusCode.BadRequest, shortPassword.StatusCode);
        using (var samePassword = await test.SendAsync(test.A, "/api/auth/password-recovery/reset", new { newPassword = OriginalPassword }, grant))
            Assert.Equal(HttpStatusCode.BadRequest, samePassword.StatusCode);
        using (var reset = await test.SendAsync(test.B, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant))
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);

        await test.AssertPasswordAsync(ChangedPassword);
        await test.AssertRevokedAsync(first, second);
        using (var replay = await test.SendAsync(test.A, "/api/auth/password-recovery/reset", new { newPassword = "different-test-password" }, grant))
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        using (var oldLogin = await test.SendAsync(test.A, "/api/auth/login", test.LoginPayload(OriginalPassword)))
            Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);
        var fresh = await test.LoginAsync(test.B, ChangedPassword);
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.A, fresh));
        await test.AssertRevokedAsync(first, second);
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task ProfilePasswordChangeRevokesTheCurrentAndOtherDeviceSessions()
    {
        await using var test = await Scenario.StartAsync();
        var first = await test.LoginAsync(test.A, OriginalPassword);
        var second = await test.LoginAsync(test.B, OriginalPassword);
        using var change = await test.SendAsync(test.A, "/api/profile/change-password",
            new { currentPassword = OriginalPassword, newPassword = ChangedPassword }, first);
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        using var response = JsonDocument.Parse(await change.Content.ReadAsStringAsync());
        Assert.True(response.RootElement.GetProperty("requiresLogin").GetBoolean());
        await test.AssertPasswordAsync(ChangedPassword);
        await test.AssertRevokedAsync(first, second);
        var fresh = await test.LoginAsync(test.B, ChangedPassword);
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.A, fresh));
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task LegacyHashUpgradeDoesNotRevokeOtherSessionsForTheSamePassword()
    {
        await using var test = await Scenario.StartAsync();
        var first = await test.LoginAsync(test.A, OriginalPassword);
        await test.UseLegacyPasswordHashAsync();
        var second = await test.LoginAsync(test.B, OriginalPassword);
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.B, first));
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.A, second));
        await test.AssertPasswordAsync(OriginalPassword, requireCurrentFormat: true);
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task LoginPausedBeforeItsRowLockCannotIssueASessionWithTheOldPasswordAfterReset()
    {
        var gate = new PasswordBoundary();
        await using var test = await Scenario.StartAsync(gate);
        var grant = await test.RecoveryGrantAsync();
        gate.PauseNextLock = true;
        var pendingLogin = test.SendAsync(test.A, "/api/auth/login", test.LoginPayload(OriginalPassword));
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var reset = await test.SendAsync(test.B, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant);
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        }
        finally { gate.Release.TrySetResult(); }
        using var login = await pendingLogin;
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);
        Assert.DoesNotContain(login.Headers.TryGetValues("Set-Cookie", out var headers) ? headers : [], h => h.StartsWith("tf_at="));
        await test.AssertPasswordAsync(ChangedPassword);
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task PasswordChangeWaitingBehindRecoveryCannotUseItsPreviouslyAuthorizedSession()
    {
        var gate = new PasswordBoundary();
        await using var test = await Scenario.StartAsync(gate);
        var old = await test.LoginAsync(test.A, OriginalPassword);
        var grant = await test.RecoveryGrantAsync();
        gate.PauseNextLock = true;
        // Even knowing the new password does not preserve authorization from
        // a session authenticated before the request waited behind recovery.
        var pendingChange = test.SendAsync(test.A, "/api/profile/change-password",
            new { currentPassword = ChangedPassword, newPassword = "third-test-password" }, old);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var reset = await test.SendAsync(test.B, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant);
            Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        }
        finally { gate.Release.TrySetResult(); }
        using var change = await pendingChange;
        Assert.Equal(HttpStatusCode.Unauthorized, change.StatusCode);
        await test.AssertPasswordAsync(ChangedPassword);
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task FailedSqlWriteKeepsSessionsRevokedAndConsumedGrantCannotBeReused()
    {
        var gate = new PasswordBoundary();
        await using var test = await Scenario.StartAsync(gate);
        var old = await test.LoginAsync(test.B, OriginalPassword);
        var grant = await test.RecoveryGrantAsync();
        gate.FailPasswordWrite = true;
        using (var reset = await test.SendAsync(test.A, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant))
            Assert.Equal(HttpStatusCode.InternalServerError, reset.StatusCode);
        gate.FailPasswordWrite = false;
        await test.AssertPasswordAsync(OriginalPassword);
        await test.AssertRevokedAsync(old);
        using (var retry = await test.SendAsync(test.B, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant))
            Assert.Equal(HttpStatusCode.BadRequest, retry.StatusCode);
        var fresh = await test.LoginAsync(test.B, OriginalPassword);
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.A, fresh));
        await test.AssertRevokedAsync(old);
    }

    [PostgresFact]
    [Trait("Category", "IdentitySecurity")]
    public async Task UnconfirmedRevocationCannotChangeSqlPassword()
    {
        await using var test = await Scenario.StartAsync();
        var old = await test.LoginAsync(test.A, OriginalPassword);
        var grant = await test.RecoveryGrantAsync();
        test.FailRevocation = true;
        using (var reset = await test.SendAsync(test.A, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant))
            Assert.Equal(HttpStatusCode.ServiceUnavailable, reset.StatusCode);
        test.FailRevocation = false;
        await test.AssertPasswordAsync(OriginalPassword);
        using (var replay = await test.SendAsync(test.B, "/api/auth/password-recovery/reset", new { newPassword = ChangedPassword }, grant))
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        // The rejected change did not invalidate a previously valid password.
        Assert.Equal(HttpStatusCode.NoContent, await test.AccessAsync(test.B, old));
    }

    private sealed class PasswordBoundary : DbCommandInterceptor
    {
        public bool PauseNextLock;
        public bool FailPasswordWrite;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (PauseNextLock && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                PauseNextLock = false;
                Entered.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (FailPasswordWrite && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal)
                && command.CommandText.Contains("\"PasswordHash\"", StringComparison.Ordinal))
                throw new InvalidOperationException("Test-only failure before SQL password write.");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class Delivery : HttpMessageHandler
    {
        public string? Code { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("delivery.test", request.RequestUri!.Host);
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Code = payload.RootElement.GetProperty("verificationCode").GetString();
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly string connection;
        private readonly IConnectionMultiplexer redis;
        private readonly Delivery delivery = new();
        private readonly IdentityUser user;
        private readonly List<WebApplication> apps = [];
        public HttpClient A { get; private set; } = null!;
        public HttpClient B { get; private set; } = null!;
        public bool FailRevocation;

        private Scenario(string connection, IConnectionMultiplexer redis)
        {
            this.connection = connection;
            this.redis = redis;
            var salt = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));
            user = new IdentityUser
            {
                Login = "security-" + Guid.NewGuid().ToString("N"), PasswordSalt = salt,
                PasswordHash = IdentityApiAccessService.HashPassword(OriginalPassword, salt),
                TelegramChatId = Random.Shared.NextInt64(1, long.MaxValue)
            };
        }

        public static async Task<Scenario> StartAsync(PasswordBoundary? boundary = null)
        {
            var connection = PostgresFactAttribute.ConnectionString();
            var parsed = new NpgsqlConnectionStringBuilder(connection);
            if (parsed.Host is not ("127.0.0.1" or "localhost" or "::1") || parsed.Database != "taskforge_identity_security_test")
                throw new InvalidOperationException("Use only the dedicated disposable loopback Identity test database.");
            var scenario = new Scenario(connection, await ConnectionMultiplexer.ConnectAsync(RedisFactAttribute.ConnectionString()));
            try
            {
                await using var db = scenario.Database();
                await db.Database.EnsureCreatedAsync();
                db.Users.Add(scenario.user);
                await db.SaveChangesAsync();
                scenario.A = await scenario.ReplicaAsync(boundary);
                scenario.B = await scenario.ReplicaAsync(null);
                return scenario;
            }
            catch { await scenario.DisposeAsync(); throw; }
        }

        private IdentityDbContext Database() => new(new DbContextOptionsBuilder<IdentityDbContext>().UseNpgsql(connection).Options);

        private async Task<HttpClient> ReplicaAsync(PasswordBoundary? boundary)
        {
            var actual = redis.GetDatabase();
            var database = RequestSecurityBehaviorTests.RedisBoundaryProxy.Create<IDatabase>((method, args) =>
            {
                if (FailRevocation && method.Name == nameof(IDatabase.StringSetAsync)
                    && args?[0] is RedisKey key && key == IdentityAuthSessions.GenerationKey(user.Id))
                    return Task.FromException<bool>(new RedisConnectionException(ConnectionFailureType.UnableToConnect,
                        "Test-only unconfirmed revocation."));
                return method.Invoke(actual, args);
            });
            var proxy = RequestSecurityBehaviorTests.RedisBoundaryProxy.Create<IConnectionMultiplexer>((method, args) =>
                method.Name == nameof(IConnectionMultiplexer.GetDatabase) ? database : method.Invoke(redis, args));
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = "identity-integration-test-key-abcdefghijklmnopqrstuvwxyz-0123456789-ABCDEFGHIJKLMN",
                ["Jwt:Issuer"] = "IdentitySecurityTests", ["Jwt:Audience"] = "IdentitySecurityTests",
                ["PasswordRecovery:SigningKey"] = "test-only-recovery-signing-key",
                ["Services:SupportBot"] = "http://delivery.test",
                ["AiAccessTelemetry:Enabled"] = "false"
            });
            builder.Services.AddSingleton<IConnectionMultiplexer>(proxy);
            builder.Services.AddSingleton<IdentityAuthRateLimiter>();
            builder.Services.AddSingleton<PasswordRecoveryState>();
            builder.Services.AddSingleton<AiAccessTelemetryClient>();
            builder.Services.AddHttpClient();
            builder.Services.AddHttpClient("password-recovery-delivery").ConfigurePrimaryHttpMessageHandler(() => delivery);
            builder.Services.AddDbContext<IdentityDbContext>(options =>
            {
                options.UseNpgsql(connection);
                if (boundary != null) options.AddInterceptors(boundary);
            });
            var app = builder.Build();
            app.UseTaskForgeRequestSecurity("identity");
            IdentityApiEndpoints.MapAuthEndpoints(app);
            IdentityApiEndpoints.MapChangePasswordEndpoint(app);
            app.MapGet("/api/profile", (HttpContext http, IConfiguration config) =>
            {
                Assert.NotNull(TaskForgeRequestSecurity.ValidateUser(http, config));
                return Results.NoContent();
            });
            await app.StartAsync();
            apps.Add(app);
            var client = new HttpClient(new HttpClientHandler { UseCookies = false })
            { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Add("X-TaskForge-CSRF", "1");
            client.DefaultRequestHeaders.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
            var bytes = user.Id.ToByteArray();
            client.DefaultRequestHeaders.Add("X-TaskForge-Client-IP", $"198.18.{bytes[0]}.{bytes[1]}");
            return client;
        }

        public object LoginPayload(string password) => new { login = user.Login, password, rememberMe = true };

        public async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, object payload, string? cookies = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
            if (cookies != null) request.Headers.Add("Cookie", cookies);
            return await client.SendAsync(request);
        }

        private static string Cookie(HttpResponseMessage response, string name) =>
            response.Headers.GetValues("Set-Cookie").Where(x => x.StartsWith(name + "=", StringComparison.Ordinal))
                .Select(x => x.Split(';')[0]).Last(x => x.Length > name.Length + 1);

        public async Task<string> LoginAsync(HttpClient client, string password)
        {
            using var response = await SendAsync(client, "/api/auth/login", LoginPayload(password));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return Cookie(response, "tf_at") + "; " + Cookie(response, "tf_rt");
        }

        public async Task<string> RecoveryGrantAsync()
        {
            using var request = await SendAsync(B, "/api/auth/password-recovery/request", new { identity = user.Login });
            Assert.Equal(HttpStatusCode.OK, request.StatusCode);
            Assert.NotNull(delivery.Code);
            var challenge = Cookie(request, "tf_prc");
            using var verify = await SendAsync(B, "/api/auth/password-recovery/verify", new { verificationCode = delivery.Code }, challenge);
            Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
            return Cookie(verify, "tf_prt");
        }

        public async Task<HttpStatusCode> AccessAsync(HttpClient client, string cookies)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/profile");
            request.Headers.Add("Cookie", cookies);
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        public async Task AssertRevokedAsync(params string[] sessions)
        {
            foreach (var cookies in sessions)
            {
                Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(A, cookies));
                Assert.Equal(HttpStatusCode.Unauthorized, await AccessAsync(B, cookies));
                using var refresh = await SendAsync(B, "/api/auth/refresh", new { }, cookies);
                Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
                using var remember = await SendAsync(A, "/api/auth/remember", new { rememberMe = true }, cookies);
                Assert.Equal(HttpStatusCode.Unauthorized, remember.StatusCode);
            }
        }

        public async Task UseLegacyPasswordHashAsync()
        {
            var legacy = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(user.PasswordSalt + ":" + OriginalPassword)));
            await using var db = Database();
            await db.Users.Where(x => x.Id == user.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PasswordHash, legacy));
        }

        public async Task AssertPasswordAsync(string expected, bool requireCurrentFormat = false)
        {
            await using var db = Database();
            var actual = await db.Users.AsNoTracking().SingleAsync(x => x.Id == user.Id);
            Assert.True(IdentityApiAccessService.VerifyPassword(expected, actual.PasswordSalt, actual.PasswordHash));
            if (requireCurrentFormat) Assert.False(IdentityApiAccessService.NeedsPasswordRehash(actual.PasswordHash));
        }

        public async ValueTask DisposeAsync()
        {
            A?.Dispose(); B?.Dispose();
            foreach (var app in apps) { await app.StopAsync(); await app.DisposeAsync(); }
            await redis.DisposeAsync();
            delivery.Dispose();
            // The dedicated database and Redis are disposable process fixtures.
            // Rows retain unique account IDs; no user database is ever cleaned.
        }
    }
}
