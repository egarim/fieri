using System.Text.Json.Nodes;
using Fieri.Cli;
using Fieri.Core;
using Xunit;

namespace Fieri.Tests;

// T-FIE-51: the skill store hash chain. With HashChain on (as for every store the CLI opens) every record
// carries "prev", the hash of the record line before it; a record removed, edited or reordered makes the store
// read report the chain as invalid, and "fieri skill head [--expect]" pins the head. Without it the store
// writes and reads exactly as before.
public sealed class SkillStoreChainTests : IDisposable
{
    readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("fieri-skill-chain-");

    public void Dispose()
    {
        try { dir.Delete(recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string PlanJson(int n) =>
        $$$"""{"steps":[{"id":"s{{{n}}}","capability":"echo","arguments":{"message":"chain {{{n}}}"}}]}""";

    FileSkillStore NewStore(string name = "skills.jsonl") => new(Path.Combine(dir.FullName, name)) { HashChain = true };

    static string Prev(string line) => JsonNode.Parse(line)!["prev"]!.GetValue<string>();

    // Three candidates, then a revocation of the first: four chained records.
    FileSkillStore Chain()
    {
        var store = NewStore();
        var first = store.Add(PlanJson(1)).Fingerprint;
        store.Add(PlanJson(2));
        store.Add(PlanJson(3));
        store.Revoke(first, "withdrawn");
        Assert.Equal(4, File.ReadAllLines(store.Path).Length);
        return store;
    }

    static void AssertChainInvalid(SkillStore store)
    {
        var refused = Assert.Throws<SkillStoreException>(() => store.List());
        Assert.Contains("hash chain is invalid", refused.Message);
        Assert.Throws<SkillStoreException>(() => store.Head());
    }

    [Fact]
    public void RecordsAreChainedFromGenesis()
    {
        var store = Chain();
        var lines = File.ReadAllLines(store.Path);
        Assert.Equal(SkillStore.GenesisHash, Prev(lines[0]));
        for (var i = 1; i < lines.Length; i++) Assert.Equal(SkillStore.RecordHash(lines[i - 1]), Prev(lines[i]));
        Assert.Equal(SkillStore.RecordHash(lines[^1]), store.Head());
    }

    [Fact]
    public void DeletedRevocationIsDetectedWhenNotLast()
    {
        var store = Chain();
        store.Add(PlanJson(4));
        var lines = File.ReadAllLines(store.Path).ToList();
        Assert.Equal("revoked", JsonNode.Parse(lines[3])!["kind"]!.GetValue<string>());

        // Without the chain the remaining records would fold to a valid store in which skill 1 is not revoked.
        lines.RemoveAt(3);
        File.WriteAllLines(store.Path, lines);

        AssertChainInvalid(store);
        Assert.Throws<SkillStoreException>(() => store.Find(FileSkillStore.FingerprintOf(PlanCodec.Parse(PlanJson(1)))));
        Assert.False(store.Matches(FileSkillStore.FingerprintOf(PlanCodec.Parse(PlanJson(1))), PlanCodec.Parse(PlanJson(1))));
    }

    [Fact]
    public void DeletedFirstRecordIsDetected()
    {
        var store = NewStore();
        store.Add(PlanJson(1));
        store.Add(PlanJson(2));
        File.WriteAllLines(store.Path, File.ReadAllLines(store.Path).Skip(1));
        AssertChainInvalid(store);
    }

    [Fact]
    public void EditedRecordIsDetected()
    {
        var store = Chain();
        var lines = File.ReadAllLines(store.Path);
        // Edit a middle record but keep its own prev, so only the successor's link (not recomputed) shows the edit.
        var edited = JsonNode.Parse(lines[1])!.AsObject();
        edited["at"] = "2020-01-01T00:00:00.000Z";
        lines[1] = edited.ToJsonString();
        Assert.Equal(Prev(File.ReadAllLines(store.Path)[1]), Prev(lines[1]));
        File.WriteAllLines(store.Path, lines);

        AssertChainInvalid(store);
    }

    [Fact]
    public void ReorderedRecordsAreDetected()
    {
        var store = Chain();
        var lines = File.ReadAllLines(store.Path);
        (lines[1], lines[2]) = (lines[2], lines[1]);
        File.WriteAllLines(store.Path, lines);

        AssertChainInvalid(store);
    }

    [Fact]
    public void RecordWithoutPrevIsRefused()
    {
        // Once the chain has started, a record cannot leave it by dropping its "prev".
        var store = NewStore();
        store.Add(PlanJson(1));
        store.Add(PlanJson(2));
        var lines = File.ReadAllLines(store.Path);
        var record = JsonNode.Parse(lines[1])!.AsObject();
        record.Remove("prev");
        lines[1] = record.ToJsonString();
        File.WriteAllLines(store.Path, lines);
        AssertChainInvalid(store);
    }

    [Fact]
    public void WithoutHashChainRecordsAndReadsAreAsBefore()
    {
        var store = new FileSkillStore(Path.Combine(dir.FullName, "plain.jsonl"));
        Assert.False(store.HashChain);
        var first = store.Add(PlanJson(1)).Fingerprint;
        store.Add(PlanJson(2));
        store.Revoke(first, "withdrawn");
        Assert.All(File.ReadAllLines(store.Path), line => Assert.False(JsonNode.Parse(line)!.AsObject().ContainsKey("prev")));

        // No chain is checked: a removed record is not detected, as before T-FIE-51. Head still names the last line.
        var lines = File.ReadAllLines(store.Path).ToList();
        lines.RemoveAt(1);
        File.WriteAllLines(store.Path, lines);
        Assert.Empty(store.List());
        Assert.Equal(SkillStore.RecordHash(lines[^1]), store.Head());
    }

    [Fact]
    public void HashChainOnAStoreWithOlderRecordsLinksToItsLastRecord()
    {
        var path = Path.Combine(dir.FullName, "older.jsonl");
        new FileSkillStore(path).Add(PlanJson(1));
        var older = File.ReadAllLines(path)[0];

        var store = new FileSkillStore(path) { HashChain = true };
        store.Add(PlanJson(2));
        Assert.Equal(SkillStore.RecordHash(older), Prev(File.ReadAllLines(path)[1]));

        // The store is chained now: an instance without HashChain keeps linking, and removing the older record shows.
        new FileSkillStore(path).Add(PlanJson(3));
        var lines = File.ReadAllLines(path);
        Assert.Equal(SkillStore.RecordHash(lines[1]), Prev(lines[2]));
        File.WriteAllLines(path, lines.Skip(1));
        AssertChainInvalid(store);
    }

    [Fact]
    public void EditedLastRecordChangesTheHead()
    {
        var store = Chain();
        var pinned = store.Head();
        var lines = File.ReadAllLines(store.Path);
        var edited = JsonNode.Parse(lines[^1])!.AsObject();
        edited["reason"] = "something else";
        lines[^1] = edited.ToJsonString();
        File.WriteAllLines(store.Path, lines);

        // The chain alone cannot see a change to the last record; the pinned head does.
        Assert.NotEqual(pinned, store.Head());
        Assert.False(store.ContainsHead(pinned));
    }

    [Fact]
    public async Task ConcurrentAppendsStayChained()
    {
        const int writers = 16;
        var path = Path.Combine(dir.FullName, "concurrent.jsonl");
        using var start = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, writers).Select(n => Task.Run(() =>
        {
            // Separate instances, as separate commands would have, all appending to one file.
            var store = new FileSkillStore(path) { HashChain = true };
            start.Wait();
            store.Add(PlanJson(n), out var added);
            return added;
        })).ToArray();
        start.Set();
        var results = await Task.WhenAll(tasks);
        Assert.All(results, Assert.True);

        var lines = File.ReadAllLines(path);
        Assert.Equal(writers, lines.Length);
        var head = SkillStore.GenesisHash;
        foreach (var line in lines)
        {
            Assert.Equal(head, Prev(line));
            head = SkillStore.RecordHash(line);
        }
        var reader = new FileSkillStore(path);
        Assert.Equal(writers, reader.List().Count);
        Assert.Equal(head, reader.Head());

        var memory = new MemorySkillStore { HashChain = true };
        await Task.WhenAll(Enumerable.Range(0, writers).Select(n => Task.Run(() => memory.Add(PlanJson(n)))));
        head = SkillStore.GenesisHash;
        foreach (var line in memory.Records)
        {
            Assert.Equal(head, Prev(line));
            head = SkillStore.RecordHash(line);
        }
        Assert.Equal(writers, memory.List().Count);
        Assert.Equal(head, memory.Head());
    }

    [Fact]
    public void HeadIsTheCurrentChainHead()
    {
        var store = new MemorySkillStore { HashChain = true };
        Assert.Equal(SkillStore.GenesisHash, store.Head());
        store.Add(PlanJson(1));
        var first = store.Head();
        Assert.Equal(SkillStore.RecordHash(store.Records[^1]), first);
        store.Add(PlanJson(2));
        Assert.Equal(SkillStore.RecordHash(store.Records[^1]), store.Head());
        Assert.NotEqual(first, store.Head());
    }

    [Fact]
    public void ContainsHeadIsTrueForTheHeadAndFalseForADifferentHash()
    {
        var store = new MemorySkillStore { HashChain = true };
        store.Add(PlanJson(1));
        var earlier = store.Head();
        store.Add(PlanJson(2));
        var head = store.Head();

        Assert.True(store.ContainsHead(head));
        Assert.True(store.ContainsHead(head.ToUpperInvariant()));
        Assert.True(store.ContainsHead(earlier));
        Assert.True(store.ContainsHead(SkillStore.GenesisHash));
        Assert.False(store.ContainsHead(SkillStore.RecordHash("a different record")));
        Assert.False(store.ContainsHead(""));
    }

    static async Task<(int Exit, string Out, string Err)> Cli(string workingDirectory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await Fieri.Cli.Program.RunAsync(args, stdout, stderr, workingDirectory);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task SkillHeadPrintsHeadAndMatchingExpectExitsZero()
    {
        var store = Chain();

        var head = await Cli(dir.FullName, "skill", "head", "--store", "skills.jsonl");
        Assert.Equal(0, head.Exit);
        var printed = JsonNode.Parse(head.Out)!["head"]!.GetValue<string>();
        Assert.Equal(store.Head(), printed);
        Assert.Matches("^[0-9a-f]{64}$", printed);

        var pinned = await Cli(dir.FullName, "skill", "head", "--expect", printed, "--store", "skills.jsonl");
        Assert.Equal(0, pinned.Exit);
        Assert.True(JsonNode.Parse(pinned.Out)!["matches"]!.GetValue<bool>());

        var other = SkillStore.RecordHash("not the head");
        var mismatch = await Cli(dir.FullName, "skill", "head", "--expect", other, "--store", "skills.jsonl");
        Assert.NotEqual(0, mismatch.Exit);
        var output = mismatch.Out + mismatch.Err;
        Assert.Contains(printed, output);
        Assert.Contains(other, output);
        Assert.Contains(printed, mismatch.Err);
        Assert.Contains(other, mismatch.Err);
        Assert.False(JsonNode.Parse(mismatch.Out)!["matches"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SkillCommandsWriteAChainedStore()
    {
        var added = await Cli(dir.FullName, "skill", "add", "plan.json", "--store", "cli.jsonl");
        Assert.NotEqual(0, added.Exit);
        File.WriteAllText(Path.Combine(dir.FullName, "plan.json"), PlanJson(1));
        added = await Cli(dir.FullName, "skill", "add", "plan.json", "--store", "cli.jsonl");
        Assert.Equal(0, added.Exit);
        var line = File.ReadAllLines(Path.Combine(dir.FullName, "cli.jsonl")).Single();
        Assert.Equal(SkillStore.GenesisHash, Prev(line));

        var head = await Cli(dir.FullName, "skill", "head", "--store", "cli.jsonl");
        Assert.Equal(SkillStore.RecordHash(line), JsonNode.Parse(head.Out)!["head"]!.GetValue<string>());
    }

    [Fact]
    public async Task SkillHeadAfterAnAppendReportsTheOldPinAsContained()
    {
        var store = Chain();
        var pinned = store.Head();
        store.Add(PlanJson(9));

        var result = await Cli(dir.FullName, "skill", "head", "--expect", pinned, "--store", "skills.jsonl");
        Assert.Equal(1, result.Exit);
        var json = JsonNode.Parse(result.Out)!;
        Assert.False(json["matches"]!.GetValue<bool>());
        Assert.True(json["containsExpected"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SkillHeadOnABrokenChainExitsOne()
    {
        var store = Chain();
        var lines = File.ReadAllLines(store.Path).ToList();
        lines.RemoveAt(1);
        File.WriteAllLines(store.Path, lines);

        var result = await Cli(dir.FullName, "skill", "head", "--store", "skills.jsonl");
        Assert.Equal(1, result.Exit);
        Assert.Contains("hash chain is invalid", result.Err);
    }

    [Fact]
    public async Task SkillHeadWithAPositionalArgumentIsAUsageError()
    {
        var result = await Cli(dir.FullName, "skill", "head", "extra", "--store", "skills.jsonl");
        Assert.Equal(2, result.Exit);
        Assert.Contains("fieri skill head", result.Err);
    }
}
