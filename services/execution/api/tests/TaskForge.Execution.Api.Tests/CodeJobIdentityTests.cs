using TaskForge.Execution.Api.Domain;
using TaskForge.Execution.Api.Services.Compute;
using Xunit;

namespace TaskForge.Execution.Api.Tests;

public sealed class CodeJobIdentityTests
{
    private static ExecutionJob Request() => new()
    {
        SubmissionId = Guid.Parse("1903c385-8f8a-4b54-a137-9a9b220da6fa"),
        AssignmentId = Guid.Parse("778d635c-a4fe-408c-aeb0-e51b99a532db"),
        UserId = Guid.Parse("1802e157-c0e7-4875-be24-b9b111da73c1"),
        Language = "python",
        Code = "print(input())",
        Input = null,
        TestsJson = "[{\"input\":\"a\",\"output\":\"a\",\"hidden\":true}]",
        CodeForbiddenCallsJson = "[\"open\"]",
        CodeRequiredCallsJson = "[]",
        TimeLimitMs = 1000,
        MemoryLimitMb = 128
    };

    [Fact]
    public void JsonbFormattingAndCompletedJobStateDoNotCreateANewOperation()
    {
        var stored = Request();
        var retry = Request();
        stored.Status = "delivered";
        stored.AttemptCount = 2;
        stored.CompletedAt = DateTimeOffset.UtcNow;
        stored.TestsJson = "[ { \"hidden\": true, \"output\": \"a\", \"input\": \"a\" } ]";
        retry.Input = "";
        Assert.True(CodeJobIdentity.SameRequest(stored, retry));
        Assert.Equal(CodeJobIdentity.Key(stored.SubmissionId!.Value), CodeJobIdentity.Key(retry.SubmissionId!.Value));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("tests")]
    [InlineData("policy")]
    [InlineData("time")]
    [InlineData("memory")]
    [InlineData("user")]
    [InlineData("assignment")]
    [InlineData("language")]
    [InlineData("input")]
    public void ReusingSubmissionForDifferentInputIsRejected(string field)
    {
        var stored = Request();
        var retry = Request();
        switch (field)
        {
            case "source": retry.Code += "\nprint(2)"; break;
            case "tests": retry.TestsJson = "[]"; break;
            case "policy": retry.CodeForbiddenCallsJson = "[]"; break;
            case "time": retry.TimeLimitMs++; break;
            case "memory": retry.MemoryLimitMb++; break;
            case "user": retry.UserId = Guid.NewGuid(); break;
            case "assignment": retry.AssignmentId = Guid.NewGuid(); break;
            case "language": retry.Language = "javascript"; break;
            case "input": retry.Input = "different"; break;
        }
        Assert.False(CodeJobIdentity.SameRequest(stored, retry));
    }

    [Fact]
    public void DifferentSubmissionsRemainIndependentEvenWithIdenticalSource()
    {
        var first = Request();
        var second = Request();
        second.SubmissionId = Guid.NewGuid();
        Assert.False(CodeJobIdentity.SameRequest(first, second));
        Assert.NotEqual(CodeJobIdentity.Key(first.SubmissionId!.Value), CodeJobIdentity.Key(second.SubmissionId.Value));
    }
}
