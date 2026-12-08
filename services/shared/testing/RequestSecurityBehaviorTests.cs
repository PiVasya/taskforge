using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using StackExchange.Redis;
using Xunit;

namespace TaskForge.Security.Tests;

// Linked into each API test project: exercise that service's actual middleware,
// with signed credentials and only the external Redis boundary substituted.
public sealed class RequestSecurityBehaviorTests
{
    [Theory]
    [InlineData("GET", "/api/profile", false)]
    [InlineData("PUT", "/api/profile", true)]
    [InlineData("GET", "/hubs/notifications", true)]
    public async Task AccountStateOutageNeverAuthorizesAnActiveSession(string method, string path, bool cookie)
    {
        using var request = new SecurityFixture { Failure = StateFailure.AccountBlock };

        var result = await request.SendAsync(method, path, cookie);

        Assert.False(result.HandlerCalled);
        Assert.Null(result.VerifiedUser);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.Status);
        Assert.Equal("AUTH_SESSION_UNAVAILABLE", result.ProblemCode);
    }

    [Fact]
    public async Task SessionStoreOutageNeverReachesTheProtectedHandler()
    {
        using var request = new SecurityFixture { Failure = StateFailure.Session };

        var result = await request.SendAsync();

        Assert.False(result.HandlerCalled);
        Assert.Null(result.VerifiedUser);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.Status);
        Assert.Equal("AUTH_SESSION_UNAVAILABLE", result.ProblemCode);
    }

    [Fact]
    public async Task ARevokedSessionCannotReuseTheSameAccessTokenOnTheNextRequest()
    {
        using var request = new SecurityFixture();
        var accepted = await request.SendAsync();
        Assert.True(accepted.HandlerCalled);
        Assert.Equal(request.UserId, accepted.VerifiedUser);
        Assert.Equal(StatusCodes.Status204NoContent, accepted.Status);

        request.SessionActive = false;
        var revoked = await request.SendAsync();

        Assert.False(revoked.HandlerCalled);
        Assert.Null(revoked.VerifiedUser);
        Assert.Equal(StatusCodes.Status401Unauthorized, revoked.Status);
        Assert.Equal("AUTH_REQUIRED", revoked.ProblemCode);
    }

    [Fact]
    public async Task PriorGenerationCannotAuthorizeEvenWhenItsSessionKeyStillExists()
    {
        using var request = new SecurityFixture();
        Assert.Equal(StatusCodes.Status204NoContent, (await request.SendAsync()).Status);
        request.CurrentGeneration = false;
        var result = await request.SendAsync();
        Assert.False(result.HandlerCalled);
        Assert.Equal(StatusCodes.Status401Unauthorized, result.Status);
    }

    [Fact]
    public async Task BlockingAnAccountTakesEffectOnAnAlreadyIssuedAccessToken()
    {
        using var request = new SecurityFixture();
        Assert.Equal(StatusCodes.Status204NoContent, (await request.SendAsync()).Status);

        request.AccountBlocked = true;
        var blocked = await request.SendAsync();

        Assert.False(blocked.HandlerCalled);
        Assert.Null(blocked.VerifiedUser);
        Assert.Equal(StatusCodes.Status423Locked, blocked.Status);
        Assert.Equal("ACCOUNT_BLOCKED", blocked.ProblemCode);
    }

    [Theory]
    [InlineData(StateFailure.Session)]
    [InlineData(StateFailure.AccountBlock)]
    public async Task PublicReadRemainsAnonymousWhenOptionalAuthenticationCannotBeVerified(StateFailure failure)
    {
        using var request = new SecurityFixture { Failure = failure };

        var result = await request.SendAsync(path: $"/api/users/{Guid.NewGuid():D}/public-profile");

        Assert.True(result.HandlerCalled);
        Assert.Equal(StatusCodes.Status204NoContent, result.Status);
        Assert.Null(result.VerifiedUser);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task PublicReadDoesNotIdentifyARevokedOrBlockedAccount(bool active, bool blocked)
    {
        using var request = new SecurityFixture { SessionActive = active, AccountBlocked = blocked };

        var result = await request.SendAsync(path: $"/api/users/{Guid.NewGuid():D}/public-profile");

        Assert.True(result.HandlerCalled);
        Assert.Equal(StatusCodes.Status204NoContent, result.Status);
        Assert.Null(result.VerifiedUser);
    }

    [Fact]
    public async Task PublicReadCanIdentifyAnActiveUnblockedAccount()
    {
        using var request = new SecurityFixture();

        var result = await request.SendAsync(path: $"/api/users/{Guid.NewGuid():D}/public-profile");

        Assert.True(result.HandlerCalled);
        Assert.Equal(request.UserId, result.VerifiedUser);
        Assert.Equal(StatusCodes.Status204NoContent, result.Status);
    }

    public enum StateFailure { None, Session, AccountBlock }

    private sealed record Response(int Status, bool HandlerCalled, Guid? VerifiedUser, string? ProblemCode);

    private sealed class SecurityFixture : IDisposable
    {
        private readonly IConfiguration config;
        private readonly ServiceProvider services;
        private readonly string accessToken;
        private readonly RedisKey sessionKey;
        private readonly RedisKey blockedKey;

        public Guid UserId { get; } = Guid.NewGuid();
        public bool SessionActive { get; set; } = true;
        public bool CurrentGeneration { get; set; } = true;
        public bool AccountBlocked { get; set; }
        public StateFailure Failure { get; set; }

        public SecurityFixture()
        {
            const string signingKey = "test-only-auth-state-key-0123456789-abcdefghijklmnopqrstuvwxyz-ABCDEFGHIJKLMN";
            config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = signingKey,
                ["Jwt:Issuer"] = "RequestSecurityTests",
                ["Jwt:Audience"] = "RequestSecurityTests"
            }).Build();
            var sessionId = Guid.NewGuid();
            sessionKey = $"tf:auth:session:v2:{{{UserId:N}}}:{sessionId:N}";
            blockedKey = $"tf:auth:blocked:{UserId:N}";
            accessToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
                issuer: config["Jwt:Issuer"], audience: config["Jwt:Audience"],
                claims: [new Claim("sub", UserId.ToString()), new Claim("tf_sid", sessionId.ToString()),
                    new Claim("token_type", "access"), new Claim(ClaimTypes.Role, "User")],
                notBefore: DateTime.UtcNow.AddMinutes(-1), expires: DateTime.UtcNow.AddMinutes(5),
                signingCredentials: new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
                    SecurityAlgorithms.HmacSha256)));

            var database = RedisBoundaryProxy.Create<IDatabase>((method, args) =>
            {
                if (method.Name == nameof(IDatabase.ScriptEvaluateAsync) && args?[1] is RedisKey[] keys
                    && keys.Length == 2 && keys[0] == sessionKey && keys[1] == $"tf:auth:generation:v2:{{{UserId:N}}}")
                    return Failure == StateFailure.Session
                        ? Task.FromException<RedisResult>(new RedisConnectionException(ConnectionFailureType.UnableToConnect,
                            "Simulated connection loss at the external Redis boundary."))
                        : Task.FromResult(RedisResult.Create((RedisValue)(SessionActive && CurrentGeneration ? 1 : 0)));
                if (method.Name == nameof(IDatabase.KeyExistsAsync) && args?[0] is RedisKey key && key == blockedKey)
                    return Failure == StateFailure.AccountBlock
                        ? Task.FromException<bool>(new RedisConnectionException(ConnectionFailureType.UnableToConnect,
                            "Simulated connection loss at the external Redis boundary."))
                        : Task.FromResult(AccountBlocked);
                throw new NotSupportedException($"Unexpected Redis operation: {method.Name}");
            });
            var redis = RedisBoundaryProxy.Create<IConnectionMultiplexer>((method, _) =>
                method.Name == nameof(IConnectionMultiplexer.GetDatabase) ? database
                    : throw new NotSupportedException($"Unexpected Redis operation: {method.Name}"));
            services = new ServiceCollection().AddSingleton(config)
                .AddSingleton<IConnectionMultiplexer>(redis).BuildServiceProvider();
        }

        public async Task<Response> SendAsync(string method = "GET", string path = "/api/profile", bool cookie = false)
        {
            var app = new ApplicationBuilder(services);
            var called = false;
            app.UseTaskForgeRequestSecurity("identity");
            app.Run(context =>
            {
                called = true;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return Task.CompletedTask;
            });
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Scheme = "https";
            http.Request.Host = new HostString("taskforge.test");
            http.Request.Method = method;
            http.Request.Path = path;
            if (cookie) http.Request.Headers.Cookie = "tf_at=" + accessToken;
            else http.Request.Headers.Authorization = "Bearer " + accessToken;
            http.Request.Headers.Origin = "https://taskforge.test";
            http.Request.Headers["X-TaskForge-CSRF"] = "1";
            using var body = new MemoryStream();
            http.Response.Body = body;

            await app.Build()(http);

            string? problemCode = null;
            if (body.Length > 0)
            {
                body.Position = 0;
                using var problem = await JsonDocument.ParseAsync(body);
                problemCode = problem.RootElement.GetProperty("code").GetString();
            }
            return new Response(http.Response.StatusCode, called, TaskForgeRequestSecurity.UserId(http, config), problemCode);
        }

        public void Dispose() => services.Dispose();
    }

    // Redis exposes wide interfaces. This strict boundary double avoids a new
    // mocking dependency and rejects operations the scenario did not arrange.
    public class RedisBoundaryProxy : DispatchProxy
    {
        private Func<MethodInfo, object?[]?, object?> invoke = null!;

        public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = Create<T, RedisBoundaryProxy>();
            ((RedisBoundaryProxy)(object)proxy).invoke = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => invoke(targetMethod ?? throw new InvalidOperationException("Missing method."), args);
    }
}
