using System.Net;
using TaskForge.Execution.Api.Services.Legacy;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class CodeVerdictDeliveryProtocolTests
{
    [Theory]
    [InlineData(200, null, false)]
    [InlineData(404, "2", true)]
    [InlineData(404, null, false)]
    [InlineData(404, "1", false)]
    [InlineData(404, "2, 1", false)]
    [InlineData(401, "2", false)]
    [InlineData(409, "2", false)]
    [InlineData(500, "2", false)]
    public async Task MissingSubmissionIsAcknowledgedOnlyByTheVersionedReceiver(int status, string? version, bool expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        if (version is not null) response.Headers.TryAddWithoutValidation("X-TaskForge-Code-Verdict-Protocol", version);
        Assert.Equal(expected, await CodeVerdictDeliveryProtocol.IsAcknowledgedAsync(response, Guid.NewGuid(), CancellationToken.None));
    }

    [Theory]
    [InlineData("Accepted", true, true)]
    [InlineData("JudgeUnavailable", true, true)]
    [InlineData("Queued", true, false)]
    [InlineData("Accepted", false, false)]
    public async Task SuccessMustAcknowledgeTheExactSubmissionAndATerminalVerdict(string status, bool sameId, bool expected)
    {
        var id = Guid.NewGuid();
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(new { ok = true, id = sameId ? id : Guid.NewGuid(), status }))
        };
        response.Headers.TryAddWithoutValidation("X-TaskForge-Code-Verdict-Protocol", "2");
        Assert.Equal(expected, await CodeVerdictDeliveryProtocol.IsAcknowledgedAsync(response, id, CancellationToken.None));
    }

    [Fact]
    public async Task CompletionSignalDoesNotWaitForRecoveryTimer()
    {
        var signal = new CodeResultDeliverySignal();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await using var reader = signal.ReadAllAsync(stop.Token).GetAsyncEnumerator();
        var received = reader.MoveNextAsync().AsTask();
        Assert.False(received.IsCompleted);
        var id = Guid.NewGuid();
        signal.Signal(id);
        Assert.True(await received.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(id, reader.Current);
    }
}
