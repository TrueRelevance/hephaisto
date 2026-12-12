using System.Text.Json;
using Hephaisto.Agent.CodeFix;
using Hephaisto.Agent.CodeFix.Contract;

namespace Hephaisto.Tests.CodeFix;

/// <summary>
/// A runner task's answer is the contract result as JSON (rc25; a coder Job's framed log block
/// before): parsed strictly, for this attempt and phase only.
/// </summary>
public sealed class CodeFixResultParserTests
{
    private static readonly Guid Attempt = Guid.Parse("0192a6f0-0000-7000-8000-000000000001");

    private static string Sample(string name) =>
        File.ReadAllText(Path.Combine(SchemaDir, "samples", "valid", name));

    internal static string SchemaDir
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Hephaisto.slnx")))
                dir = dir.Parent;

            return Path.Combine(dir!.FullName, "src", "Hephaisto.Agent", "CodeFix", "Contract", "schemas");
        }
    }

    private static string Compact(string json) => JsonSerializer.Serialize(JsonDocument.Parse(json).RootElement);

    [Fact]
    public void ValidPlan_Parses()
    {
        var parse = CodeFixResultParser.ParsePlan(Compact(Sample("plan-result.json")), Attempt);

        parse.Ok.Should().BeTrue(parse.Violation);
        parse.Result!.Outcome.Should().Be("planned");
    }

    [Fact]
    public void ValidImplement_Parses()
    {
        var parse = CodeFixResultParser.ParseImplement(Compact(Sample("implement-result.json")), Attempt);

        parse.Ok.Should().BeTrue(parse.Violation);
        parse.Result!.PrNumber.Should().Be(7);
    }

    [Fact]
    public void AnUnknownMember_IsAViolation()
    {
        var json = Compact(Sample("plan-result.json")).Replace("\"outcome\"", "\"extra\":1,\"outcome\"", StringComparison.Ordinal);

        CodeFixResultParser.ParsePlan(json, Attempt).Violation.Should().Contain("contract");
    }

    [Fact]
    public void AnotherAttemptsResult_ChangesNothing()
    {
        var parse = CodeFixResultParser.ParsePlan(Compact(Sample("plan-result.json")), Guid.NewGuid());

        parse.Ok.Should().BeFalse();
        parse.Violation.Should().Contain("attempt");
    }

    [Fact]
    public void APlanResultOffered_AsAnImplementResult_IsRefused()
    {
        CodeFixResultParser.ParseImplement(Compact(Sample("plan-result.json")), Attempt).Ok.Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public void NoResult_IsAViolation(string? json)
    {
        CodeFixResultParser.ParsePlan(json, Attempt).Ok.Should().BeFalse();
    }

    [Fact]
    public void AnOversizedPayload_IsAViolation()
    {
        var huge = "{\"x\":\"" + new string('a', CodeFixResultParser.MaxPayloadBytes + 10) + "\"}";

        CodeFixResultParser.ParsePlan(huge, Attempt).Violation.Should().Contain("larger");
    }

    // --- post-conditions ---------------------------------------------------------------------

    private static CodeFixImplementResult Opened(string url = "https://github.com/Flou21/hephaisto-fixture-dotnet/pull/7",
        string branch = "hephaisto/codefix-0192a6f00000", bool build = true, bool tests = true) => new()
    {
        AttemptId = Attempt,
        Outcome = "pr_opened",
        Branch = branch,
        PrUrl = url,
        PrNumber = 7,
        BaseCommit = null,
        Files = [],
        BuildPassed = build,
        TestsPassed = tests,
        LogTail = string.Empty,
        Deviations = [],
        CostUsd = 1,
        SessionId = null,
        Error = null,
        DeniedToolCalls = [],
    };

    private static string? Check(CodeFixImplementResult r) => CodeFixResultParser.CheckImplementPostConditions(
        r, "hephaisto/codefix-0192a6f00000", "https://github.com/Flou21/hephaisto-fixture-dotnet.git", ["github.com"], requireGreenBuild: true);

    [Fact]
    public void AGreenPrOnTheMappedRepo_FromTheAssignedBranch_Passes() => Check(Opened()).Should().BeNull();

    [Fact]
    public void AForeignRepository_IsRefused() =>
        Check(Opened(url: "https://github.com/someone/else/pull/7")).Should().Contain("not on the mapped repository");

    [Fact]
    public void AForeignHost_IsRefused() =>
        Check(Opened(url: "https://evil.example/Flou21/hephaisto-fixture-dotnet/pull/7")).Should().Contain("not allowed");

    [Fact]
    public void ADifferentBranch_IsRefused() => Check(Opened(branch: "main")).Should().Contain("assigned branch");

    [Fact]
    public void ARedBuild_IsRefused() => Check(Opened(tests: false)).Should().Contain("not green");

    [Fact]
    public void RedTests_AreAcceptable_WhenThePlanNeverPromisedTests()
    {
        CodeFixResultParser.CheckImplementPostConditions(
                Opened(tests: false), "hephaisto/codefix-0192a6f00000", "https://github.com/Flou21/hephaisto-fixture-dotnet.git",
                ["github.com"], requireGreenBuild: true, requireTests: false)
            .Should().BeNull();

        CodeFixResultParser.CheckImplementPostConditions(
                Opened(build: false), "hephaisto/codefix-0192a6f00000", "https://github.com/Flou21/hephaisto-fixture-dotnet.git",
                ["github.com"], requireGreenBuild: true, requireTests: false)
            .Should().Contain("build", "the build is required whatever the plan promised");
    }

    [Fact]
    public void ANoPrOutcome_HasNothingToCheck() => Check(Opened() with { Outcome = "tests_failed", PrUrl = null }).Should().BeNull();
}
