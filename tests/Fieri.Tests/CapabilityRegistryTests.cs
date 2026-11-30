using System.Text.Json;
using Fieri.Core;
using Xunit;

// REQ-3 / T-FIE-03: typed capability registry and deterministic plan executor.
public sealed class CapabilityRegistryTests
{
    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
    static Step S(string id, string capability, string args = "{}") => new(id, capability, J(args));

    sealed class Counter { public List<string> Calls { get; } = []; }

    static CapabilityRegistry Registry(Counter counter, params string[] names)
    {
        var registry = new CapabilityRegistry();
        foreach (var name in names)
            registry.Register(name, ObjectSchema.Empty, new ObjectSchema(new SchemaField("echo", SchemaType.Any)), CapabilityEffect.None,
                (input, _) => { counter.Calls.Add(name); return ValueTask.FromResult(J($"{{\"echo\":{input.GetRawText()}}}")); });
        return registry;
    }

    [Fact]
    public void RegisteredCapabilityExposesSchemasAndEffect()
    {
        var registry = new CapabilityRegistry();
        var input = new ObjectSchema(new SchemaField("path", SchemaType.String));
        var output = new ObjectSchema(new SchemaField("content", SchemaType.String));
        registry.Register("file.read", input, output, CapabilityEffect.Read, (_, _) => ValueTask.FromResult(J("{\"content\":\"\"}")));

        var descriptor = registry.Describe("file.read");
        Assert.NotNull(descriptor);
        Assert.Equal(new ObjectSchema(new SchemaField("path", SchemaType.String)), descriptor.InputSchema);
        Assert.Equal(new ObjectSchema(new SchemaField("content", SchemaType.String)), descriptor.OutputSchema);
        Assert.Equal([new SchemaField("path", SchemaType.String)], descriptor.InputSchema.Fields);
        Assert.Equal([new SchemaField("content", SchemaType.String)], descriptor.OutputSchema.Fields);
        Assert.Equal(CapabilityEffect.Read, descriptor.Effect);
        Assert.Equal("{path: string}", descriptor.InputSchema.ToString());
        Assert.Equal("{content: string}", descriptor.OutputSchema.ToString());
    }

    [Fact]
    public void DuplicateRegistrationIsRejected()
    {
        var registry = Registry(new Counter(), "noop");
        Assert.Throws<ArgumentException>(() => registry.Register("noop", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, (v, _) => ValueTask.FromResult(v)));
    }

    [Fact]
    public void SchemaValidationChecksTypesMissingAndExtraFields()
    {
        var schema = new ObjectSchema(new SchemaField("path", SchemaType.String));
        Assert.Null(schema.Validate(J("{\"path\":\"a.txt\"}")));
        Assert.NotNull(schema.Validate(J("{\"path\":1}")));
        Assert.NotNull(schema.Validate(J("{}")));
        Assert.NotNull(schema.Validate(J("{\"path\":\"a\",\"x\":1}")));
        Assert.NotNull(schema.Validate(J("[]")));
    }

    [Fact]
    public async Task UnknownCapabilityWithEmptyRegistryFailsWithoutRunning()
    {
        var plan = new Plan([S("one", "lua.eval")]);
        var evidence = await new PlanExecutor(new CapabilityRegistry()).ExecuteAsync(plan);
        Assert.Equal(ExecutionStatus.UnknownCapability, evidence.Status);
        Assert.False(evidence.Succeeded);
        Assert.Equal(PlanFingerprint.Compute(plan), evidence.PlanFingerprint);
        Assert.False(string.IsNullOrEmpty(evidence.PlanFingerprint));
        Assert.Empty(evidence.Steps);
    }

    [Fact]
    public async Task CapabilityRequiringAuthorizationWithoutGrantIsRejectedBeforeAnyStep()
    {
        var counter = new Counter();
        var registry = Registry(counter, "noop");
        registry.Register("file.write", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.Write,
            (v, _) => { counter.Calls.Add("file.write"); return ValueTask.FromResult(v); }, requiresAuthorization: true);
        var plan = new Plan([S("a", "noop"), S("b", "file.write")]);

        var evidence = await new PlanExecutor(registry).ExecuteAsync(plan, new HashSet<string>());
        Assert.Equal(ExecutionStatus.UnauthorizedCapability, evidence.Status);
        Assert.Empty(evidence.Steps);
        Assert.Empty(counter.Calls);

        var granted = await new PlanExecutor(registry).ExecuteAsync(plan, new HashSet<string> { "file.write" });
        Assert.Equal(ExecutionStatus.Completed, granted.Status);
        Assert.Equal(["noop", "file.write"], counter.Calls);
    }

    [Fact]
    public async Task UnknownLaterStepPreventsEarlierAuthorizedStep()
    {
        var counter = new Counter();
        var registry = Registry(counter, "noop");
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("first", "noop"), S("second", "bad.cap")]), new HashSet<string> { "noop" });
        Assert.Equal(ExecutionStatus.UnknownCapability, evidence.Status);
        Assert.Empty(evidence.Steps);
        Assert.Empty(counter.Calls);
    }

    [Fact]
    public async Task InvalidInputIsRejectedBeforeAnyStep()
    {
        var counter = new Counter();
        var registry = Registry(counter, "noop");
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("a", "noop"), S("b", "noop", "{\"x\":1}")]));
        Assert.Equal(ExecutionStatus.InvalidInput, evidence.Status);
        Assert.Empty(counter.Calls);
    }

    [Fact]
    public async Task AlreadyCancelledTokenRunsNoStep()
    {
        var counter = new Counter();
        var registry = Registry(counter, "a", "b");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("one", "a"), S("two", "b")]), new HashSet<string> { "a", "b" }, cts.Token);
        Assert.Equal(ExecutionStatus.Cancelled, evidence.Status);
        Assert.Empty(evidence.Steps);
        Assert.Empty(counter.Calls);
        Assert.False(string.IsNullOrEmpty(evidence.PlanFingerprint));
    }

    [Fact]
    public async Task CancellationBetweenStepsStopsRemainingSteps()
    {
        using var cts = new CancellationTokenSource();
        var calls = new List<string>();
        var registry = new CapabilityRegistry();
        registry.Register("a", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, (v, _) => { calls.Add("a"); cts.Cancel(); return ValueTask.FromResult(v); });
        registry.Register("b", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, (v, _) => { calls.Add("b"); return ValueTask.FromResult(v); });
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("one", "a"), S("two", "b")]), null, cts.Token);
        Assert.Equal(ExecutionStatus.Cancelled, evidence.Status);
        Assert.Equal(["a"], calls);
        Assert.Equal("one", Assert.Single(evidence.Steps).StepId);
    }

    [Fact]
    public async Task SuccessfulPlanReturnsOrderedStepsWithInputsOutputsAndCompleted()
    {
        var counter = new Counter();
        var registry = Registry(counter, "a", "b");
        var plan = new Plan([S("first", "a", "{}"), S("second", "b", "{}")]);
        var evidence = await new PlanExecutor(registry).ExecuteAsync(plan);

        Assert.Equal(ExecutionStatus.Completed, evidence.Status);
        Assert.True(evidence.Succeeded);
        Assert.False(string.IsNullOrEmpty(evidence.PlanFingerprint));
        Assert.Equal(["first", "second"], evidence.Steps.Select(s => s.StepId));
        Assert.Equal(["a", "b"], evidence.Steps.Select(s => s.Capability));
        Assert.All(evidence.Steps, s =>
        {
            Assert.True(s.Succeeded);
            Assert.Null(s.Error);
            Assert.Equal("{}", s.Input.GetRawText());
            Assert.Equal("{\"echo\":{}}", s.Output!.Value.GetRawText());
        });
        Assert.Equal(["a", "b"], counter.Calls);
    }

    [Fact]
    public async Task FailingStepRecordsErrorAndStopsPlan()
    {
        var calls = new List<string>();
        var registry = new CapabilityRegistry();
        registry.Register("fail", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, (_, _) => throw new InvalidOperationException("secret detail"));
        registry.Register("b", ObjectSchema.Empty, ObjectSchema.Empty, CapabilityEffect.None, (v, _) => { calls.Add("b"); return ValueTask.FromResult(v); });
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("one", "fail"), S("two", "b")]));
        Assert.Equal(ExecutionStatus.StepFailed, evidence.Status);
        var step = Assert.Single(evidence.Steps);
        Assert.False(step.Succeeded);
        Assert.Null(step.Output);
        Assert.NotNull(step.Error);
        Assert.DoesNotContain("secret", step.Error);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task OutputNotMatchingSchemaFailsStep()
    {
        var registry = new CapabilityRegistry();
        registry.Register("file.read", new ObjectSchema(new SchemaField("path", SchemaType.String)), new ObjectSchema(new SchemaField("content", SchemaType.String)),
            CapabilityEffect.Read, (_, _) => ValueTask.FromResult(J("{\"content\":5}")));
        var evidence = await new PlanExecutor(registry).ExecuteAsync(new Plan([S("one", "file.read", "{\"path\":\"a.txt\"}")]));
        Assert.Equal(ExecutionStatus.StepFailed, evidence.Status);
        Assert.NotNull(Assert.Single(evidence.Steps).Error);
    }

    [Fact]
    public async Task LogicallyIdenticalPlansHaveSameFingerprint()
    {
        var registry = Registry(new Counter(), "a", "b");
        var plan1 = new Plan([S("first", "a", "{\"x\":1,\"y\":[true,null]}"), S("second", "b")]);
        var plan2 = PlanCodec.Parse("""
            { "steps": [
                { "capability": "a", "arguments": { "y": [ true, null ], "x": 1 }, "id": "first" },
                { "id": "second", "capability": "b", "arguments": {   } } ] }
            """);
        var executor = new PlanExecutor(registry);
        var e1 = await executor.ExecuteAsync(plan1);
        var e2 = await executor.ExecuteAsync(plan2);
        Assert.Equal(e1.PlanFingerprint, e2.PlanFingerprint);
        Assert.NotEqual(PlanFingerprint.Compute(plan1), PlanFingerprint.Compute(new Plan([S("first", "a", "{\"x\":2,\"y\":[true,null]}"), S("second", "b")])));
        Assert.NotEqual(PlanFingerprint.Compute(plan1), PlanFingerprint.Compute(new Plan([S("second", "b"), S("first", "a", "{\"x\":1,\"y\":[true,null]}")])));
    }

    [Fact]
    public async Task SamePlanTwiceProducesSameOrderedStepResults()
    {
        var plan = new Plan([S("first", "a", "{\"n\":1}"), S("second", "b", "{\"n\":2}")]);
        var registry = new CapabilityRegistry();
        foreach (var name in new[] { "a", "b" })
            registry.Register(name, new ObjectSchema(new SchemaField("n", SchemaType.Number)), new ObjectSchema(new SchemaField("echo", SchemaType.Any)),
                CapabilityEffect.None, (input, _) => ValueTask.FromResult(J($"{{\"echo\":{input.GetRawText()}}}")));
        var executor = new PlanExecutor(registry);

        var first = await executor.ExecuteAsync(plan);
        var second = await executor.ExecuteAsync(plan);
        Assert.Equal(ExecutionStatus.Completed, first.Status);
        Assert.Equal(first.Status, second.Status);
        Assert.Equal(first.PlanFingerprint, second.PlanFingerprint);
        Assert.Equal(Render(first), Render(second));
        Assert.Equal(["first", "second"], second.Steps.Select(s => s.StepId));
    }

    static string[] Render(ExecutionEvidence e) =>
        e.Steps.Select(s => $"{s.StepId}|{s.Capability}|{s.Input.GetRawText()}|{s.Output?.GetRawText()}|{s.Error}").ToArray();
}
