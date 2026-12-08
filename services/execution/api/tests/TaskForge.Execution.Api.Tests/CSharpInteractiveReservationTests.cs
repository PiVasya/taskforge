using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Runner.Models;
using Runner.Services;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class CSharpInteractiveReservationTests
{
    [Fact]
    public async Task RealRunnerReservationSharesHttpGateReleasesAndRequiresExactSourceSignature()
    {
        using var key = RSA.Create(3072);
        var keyPath = Path.GetTempFileName();
        File.WriteAllText(keyPath, key.ExportSubjectPublicKeyInfoPem());
        var previousKey = Environment.GetEnvironmentVariable("CODE_ANALYZER_PUBLIC_KEY_PATH");
        var previousPort = Environment.GetEnvironmentVariable("INTERACTIVE_PORT");
        var previousVersion = Environment.GetEnvironmentVariable("CODE_ANALYZER_POLICY_VERSION");
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        Environment.SetEnvironmentVariable("CODE_ANALYZER_PUBLIC_KEY_PATH", keyPath);
        Environment.SetEnvironmentVariable("CODE_ANALYZER_POLICY_VERSION", "2026-07-28.4");
        Environment.SetEnvironmentVariable("INTERACTIVE_PORT", port.ToString(CultureInfo.InvariantCulture));
        try
        {
            using var verifier = new PolicyAttestationVerifier();
            var compiler = new RecordingCompiler();
            var gate = new RunnerJobGate();
            using var server = new InteractiveConsoleServer(compiler, gate, verifier,
                NullLogger<InteractiveConsoleServer>.Instance);
            await server.StartAsync(CancellationToken.None);
            try
            {
                using (var first = await ConnectAsync(port))
                using (var reader = new StreamReader(first.GetStream()))
                {
                    await SendAsync(first, new { type = "reserve" });
                    Assert.Equal("reserved", await ReplyTypeAsync(reader));
                    Assert.False(gate.TryEnter()); // /run and /run-tests own this same gate.
                    using (var second = await ConnectAsync(port))
                    using (var secondReader = new StreamReader(second.GetStream()))
                    {
                        await SendAsync(second, new { type = "reserve" });
                        Assert.Equal("busy", await ReplyTypeAsync(secondReader));
                    }
                    await SendAsync(first, new { type = "start", code = "Console.WriteLine(1);" });
                    Assert.Equal("error", await ReplyTypeAsync(reader));
                    Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.Equal(0, compiler.Calls);
                    Assert.True(gate.TryEnter());
                    gate.Exit();
                }

                // Closing an API connection while it owns a reservation releases
                // the runner without a Redis timeout or a background scan.
                using (var disconnected = await ConnectAsync(port))
                using (var reader = new StreamReader(disconnected.GetStream()))
                {
                    await SendAsync(disconnected, new { type = "reserve" });
                    Assert.Equal("reserved", await ReplyTypeAsync(reader));
                }
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
                    await gate.EnterAsync(deadline.Token);
                gate.Exit();

                const string source = "Console.WriteLine(42);";
                var attestation = Sign(key, source);
                using (var approved = await ConnectAsync(port))
                using (var reader = new StreamReader(approved.GetStream()))
                {
                    await SendAsync(approved, new { type = "reserve" });
                    Assert.Equal("reserved", await ReplyTypeAsync(reader));
                    await SendAsync(approved, new { type = "start", code = source, attestation });
                    Assert.Equal("status", await ReplyTypeAsync(reader));
                    Assert.Equal("output", await ReplyTypeAsync(reader));
                    Assert.Equal("exit", await ReplyTypeAsync(reader));
                    Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.Equal(1, compiler.Calls);
                    Assert.Equal(source, compiler.LastSource);
                }
                Assert.True(gate.TryEnter());
                gate.Exit();

                using (var altered = await ConnectAsync(port))
                using (var reader = new StreamReader(altered.GetStream()))
                {
                    await SendAsync(altered, new { type = "start", code = source + "\n", attestation });
                    Assert.Equal("error", await ReplyTypeAsync(reader));
                    Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3)));
                    Assert.Equal(1, compiler.Calls);
                }
            }
            finally
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await server.StopAsync(stop.Token);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODE_ANALYZER_PUBLIC_KEY_PATH", previousKey);
            Environment.SetEnvironmentVariable("INTERACTIVE_PORT", previousPort);
            Environment.SetEnvironmentVariable("CODE_ANALYZER_POLICY_VERSION", previousVersion);
            File.Delete(keyPath);
        }
    }

    private static async Task<TcpClient> ConnectAsync(int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (true)
        {
            var client = new TcpClient { NoDelay = true };
            try { await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token); return client; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
            {
                client.Dispose();
                // .NET 10 starts BackgroundService.ExecuteAsync on the thread
                // pool, so StartAsync may complete before the listener binds.
                await Task.Delay(20, timeout.Token);
            }
            catch { client.Dispose(); throw; }
        }
    }

    private static async Task SendAsync(TcpClient client, object message) =>
        await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message) + "\n"));

    private static async Task<string?> ReplyTypeAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotNull(line);
        using var document = JsonDocument.Parse(line);
        return document.RootElement.GetProperty("type").GetString();
    }

    private static PolicyAttestation Sign(RSA key, string source)
    {
        var issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
        var expires = issued + 60;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();
        const string schema = "taskforge-code-policy-attestation-v2";
        const string policy = "2026-07-28.4";
        const string nonce = "00112233445566778899aabbccddeeff";
        var canonical = string.Join("\n", schema, "csharp", "standard", hash, policy,
            issued.ToString(CultureInfo.InvariantCulture), expires.ToString(CultureInfo.InvariantCulture), nonce, "");
        return new PolicyAttestation
        {
            Schema = schema, Language = "csharp", Profile = "standard", SourceSha256 = hash,
            PolicyVersion = policy, IssuedAtUnix = issued, ExpiresAtUnix = expires, Nonce = nonce,
            SignatureB64 = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(canonical),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        };
    }

    private sealed class RecordingCompiler : IRoslynCompilationService
    {
        internal int Calls { get; private set; }
        internal string? LastSource { get; private set; }
        public RoslynCompilationResult Compile(string code, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastSource = code;
            // The production TCP admission and signature checks run. A controlled
            // compile error ends the session without requiring a native sandbox.
            return RoslynCompilationResult.CompilationError("fixture compile error");
        }
    }
}
