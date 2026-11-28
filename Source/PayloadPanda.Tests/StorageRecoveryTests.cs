using System.Text.Json;
using PayloadPanda.Models;
using PayloadPanda.Services;

namespace PayloadPanda.Tests;

// These services normally locate files through the process-wide data directory.
[CollectionDefinition("Isolated data directory", DisableParallelization = true)]
public class IsolatedDataDirectoryCollection;

[Collection("Isolated data directory")]
public class StorageRecoveryTests : IDisposable
{
    private readonly TempFiles _files = new();
    private readonly string? _previous = Environment.GetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable);

    public StorageRecoveryTests() =>
        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _files.PathFor(""));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _previous);
        _files.Dispose();
    }

    [Fact]
    public async Task All_writers_to_the_same_history_keep_their_entries()
    {
        var writers = Enumerable.Range(0, 6).Select(_ => new PersistenceService()).ToArray();
        var writes = writers.Select((writer, i) => writer.SaveHistoryAsync([new() { Url = "/" + i }], 20));
        await Task.WhenAll(writes);
        var entries = await writers[0].LoadHistoryAsync();
        Assert.Equal(writers.Length, entries.Select(i => i.Url).Distinct().Count());
    }

    [Theory]
    [InlineData("{\"info\":{},\"item\":[]}")]
    [InlineData("[{\"name\":\"other file\"}]")]
    [InlineData("[{\"url\":\"https://example.test/bookmark\"}]")]
    [InlineData("[null]")]
    [InlineData("null")]
    [InlineData("[")]
    public async Task An_incompatible_file_survives_read_merge_and_clear(string original)
    {
        var path = _files.PathFor("other.json");
        await File.WriteAllTextAsync(path, original);
        var service = new PersistenceService();
        service.SetHistoryFilePath(path);
        await Assert.ThrowsAsync<JsonException>(service.LoadHistoryAsync);
        await Assert.ThrowsAsync<JsonException>(() => service.SaveHistoryAsync([new() { Url = "/one" }], 10));
        await Assert.ThrowsAsync<JsonException>(() => service.SaveHistoryAsync([], 10, mergeWithDisk: false));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"tabs\":[{}]}")]
    [InlineData("{\"tabs\":[{\"request\":null}]}")]
    public async Task A_failed_tab_read_is_distinct_from_a_missing_session(string original)
    {
        var service = new RequestTabSessionService();
        Assert.Null(await service.LoadAsync());
        await File.WriteAllTextAsync(_files.PathFor("tabs.json"), original);
        await Assert.ThrowsAsync<JsonException>(service.LoadAsync);
    }

    [Fact]
    public async Task Later_tab_snapshot_wins_after_overlapping_saves()
    {
        static RequestTabSession Session(string body) => new()
        {
            Tabs = [new() { Request = new() { BodyText = body } }]
        };

        var service = new RequestTabSessionService();
        var first = service.SaveAsync(Session(new string('a', 2 * 1024 * 1024)));
        var last = service.SaveAsync(Session("latest"));
        await Task.WhenAll(first, last);
        Assert.Equal("latest", (await service.LoadAsync())!.Tabs.Single().Request.BodyText);
    }

    [Fact]
    public async Task A_failed_replacement_rolls_back_updates_and_keeps_the_original()
    {
        var service = new EnvironmentService();
        var old = new EnvironmentModel { Name = "Original" };
        var globals = new EnvironmentModel { Variables = [new() { Key = "keep", Value = "before" }] };
        await service.SaveGlobalsAsync(globals);
        await service.SaveAsync(old);
        var first = new EnvironmentModel { Name = "First replacement" };
        var blocked = new EnvironmentModel { Name = "Blocked replacement" };
        Directory.CreateDirectory(_files.PathFor(Path.Combine("environments", blocked.Id + ".json")));
        globals.Variables[0].Value = "after";

        Assert.ThrowsAny<IOException>(() => service.SaveEdits(globals, [first, blocked], [old.Id]));
        Assert.Equal("before", (await service.LoadGlobalsAsync()).EnabledVariables()["keep"]);
        Assert.Equal(old.Id, Assert.Single(await service.LoadAllAsync()).Id);
    }

    [Fact]
    public void Editor_preserves_script_changes_to_untouched_keys()
    {
        var original = new EnvironmentModel { Variables = [new() { Key = "a", Value = "1" }, new() { Key = "b", Value = "2" }] };
        var edited = original.Clone();
        edited.Variables[0].Value = "edit";
        var live = original.Clone();
        live.Variables.RemoveKey("b");
        live.Variables.SetValue("new", "script");
        edited.MergeUneditedVariables(original, live);
        Assert.Equal(new Dictionary<string, string> { ["a"] = "edit", ["new"] = "script" }, edited.EnabledVariables());
    }
}
