using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using PayloadPanda.Models;
using PayloadPanda.Services;
using PayloadPanda.ViewModels;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace PayloadPanda.Windows.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly DirectoryInfo _data = Directory.CreateTempSubdirectory("PayloadPanda-WindowsTests-");
    private readonly string? _previous = Environment.GetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable);
    private readonly PersistenceService _persistence = new();
    private readonly SavedRequestService _library = new();
    private readonly RequestTabSessionService _session = new();
    private readonly CollectionService _collections = new();
    private readonly EnvironmentService _environments = new();

    public WorkspaceTests() => Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _data.FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _previous);
        _data.Delete(recursive: true);
    }

    private string FilePath(string name) => Path.Combine(_data.FullName, name);
    private MainViewModel Shell() => new(new(), new(), _persistence, new(), _library, _session, _collections, _environments);

    [Fact]
    public async Task Edits_during_a_script_do_not_change_the_send_or_its_history()
    {
        var main = Shell();
        await main.Environments.LoadFromDiskAsync();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var root = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
        var tab = main.SelectedTab!;
        tab.RequestUrl = root + "/before";
        tab.PreRequestScript = "pm.request.headers.add('X-Original', pm.request.url.toString());";
        var sending = tab.SendCommand.ExecuteAsync(null);
        tab.RequestUrl = root + "/after";
        tab.SelectedMethod = HttpMethodType.DELETE;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = peer.GetStream();
        using var reader = new StreamReader(stream);
        var headers = new List<string>();
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
            headers.Add(line);
        await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
        await sending.WaitAsync(timeout.Token);
        await main.FlushForCloseAsync(timeout.Token);

        Assert.Equal("GET /before HTTP/1.1", headers[0]);
        Assert.Contains($"X-Original: {root}/before", headers);
        Assert.Equal(root + "/before", Assert.Single(await _persistence.LoadHistoryAsync()).Url);
        Assert.Equal(root + "/after", tab.RequestUrl);
    }

    [Fact]
    public async Task Migrated_and_hidden_passwords_stay_out_of_every_local_store()
    {
        var request = new RequestModel { Url = "https://example.test", BodyMode = BodyMode.FormUrlEncoded, BodyText = "password=original123" };
        request.Normalize();
        var field = Assert.Single(request.FormFields);
        field.Value = "replacement123";
        Assert.Empty(request.BodyText);
        field.Kind = FormFieldKind.File;
        request.BodyMode = BodyMode.FormData;
        var saved = new SavedRequest { Request = request };
        await _library.SaveAsync(saved);
        await _collections.SaveAsync(new() { Items = [new() { Request = request }] });
        await _session.SaveAsync(new() { Tabs = [new() { Request = request }] });
        await _persistence.SaveHistoryAsync([new() { Url = request.Url, RequestSnapshot = _persistence.SerializeRequest(request) }], 500);

        foreach (var file in _data.EnumerateFiles("*.json", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file.FullName);
            Assert.DoesNotContain("original123", text);
            Assert.DoesNotContain("replacement123", text);
            Assert.Contains("DPAPI:", text);
        }
        var restored = Assert.Single(await _library.LoadAllAsync());
        Assert.Equal("replacement123", restored.Request.FormFields.Single().Value);
        await _persistence.SaveRequestAsync(request, FilePath("export.json"));
        Assert.Contains("replacement123", await File.ReadAllTextAsync(FilePath("export.json")));
    }

    [Fact]
    public async Task Unreadable_values_survive_tab_autosave_and_unrelated_environment_edits()
    {
        const string broken = "DPAPI:unreadable";
        var main = Shell();
        await File.WriteAllTextAsync(FilePath("tabs.json"), """
            {"tabs":[{"request":{"authToken":"DPAPI:unreadable","headers":[{"key":"Authorization","value":"DPAPI:header"}],
                "queryParams":[{"key":"key","value":"DPAPI:query"}],"formFields":[{"key":"password","value":"DPAPI:form"}]}}]}
            """);
        await main.RestoreTabsFromDiskAsync();
        var tab = main.SelectedTab!;
        Assert.Empty(tab.AuthToken);
        Assert.Empty(tab.RequestHeaders.Single().Value);
        tab.RequestUrl = "https://example.test";
        await main.SaveTabsSessionNowAsync();
        var text = await File.ReadAllTextAsync(FilePath("tabs.json"));
        foreach (var value in new[] { broken, "DPAPI:header", "DPAPI:query", "DPAPI:form" })
            Assert.Contains(value, text);

        tab.AuthToken = "new-token";
        await main.FlushForCloseAsync(CancellationToken.None);
        Assert.DoesNotContain(broken, await File.ReadAllTextAsync(FilePath("tabs.json")));
        Assert.Equal("new-token", (await _session.LoadAsync())!.Tabs.Single().Request.AuthToken);

        var set = new EnvironmentModel { Variables = [new() { Key = "token", IsSecret = true, Value = broken }] };
        await _environments.SaveAsync(set);
        await main.Environments.LoadFromDiskAsync();
        Assert.True(main.Environments.Items.Single().SecretsUnreadable);
        var edited = main.Environments.Items.Single().Clone();
        edited.Name = "renamed";
        Assert.True(await main.Environments.ApplyEditsAsync(main.Environments.Globals, [edited]));
        Assert.Contains(broken, await File.ReadAllTextAsync(FilePath($"environments/{set.Id}.json")));
    }

    [Fact]
    public void Query_auth_and_sensitive_rows_stay_protected_after_collection_round_trip()
    {
        var c = PostmanCollectionConverter.Import("""
            {"item":[{"request":{"url":"https://example.test/api","auth":{"type":"apikey","apikey":[
             {"key":"key","value":"subscription"},{"key":"value","value":"custom123"},{"key":"in","value":"query"}]}}}]}
            """).Collection;
        c.Items[0].Request!.QueryParams.Add(new() { Key = "api_key", Value = "standard123" });
        var imported = PostmanCollectionConverter.Import(PostmanCollectionConverter.Export(c)).Collection.Items[0].Request!;
        var tab = Shell().SelectedTab!;
        tab.LoadRequestDraft(imported, "", true);
        var model = tab.BuildRequestModel();
        Assert.Equal("https://example.test/api", model.Url);
        var json = _persistence.SerializeRequest(model);
        Assert.DoesNotContain("custom123", json);
        Assert.DoesNotContain("standard123", json);
        var restored = _persistence.DeserializeRequest(json, out var ok)!;
        Assert.True(ok);
        Assert.Equal("/api?subscription=custom123&api_key=standard123", RequestComposer.BuildUri(restored).PathAndQuery);
    }

    [Fact]
    public async Task Failed_settings_read_disables_scripts_and_preserves_the_file()
    {
        var path = FilePath("settings.json");
        const string original = """{"runScripts":false,"curlExportStyle":"unknown"}""";
        await File.WriteAllTextAsync(path, original);
        var main = Shell();
        await Assert.ThrowsAnyAsync<JsonException>(main.LoadSettingsFromDiskAsync);
        Assert.False(main.CurrentSettings.RunScripts);
        main.RememberActiveEnvironment(Guid.NewGuid());
        await main.FlushForCloseAsync(CancellationToken.None);
        Assert.Equal(original, await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task Clear_history_survives_a_new_send_from_a_stale_instance()
    {
        var a = Shell();
        var b = new MainViewModel(new(), new(), new(), new(), new(), new(), new(), new());
        a.AddHistoryItem(new() { Url = "old" });
        await a.FlushForCloseAsync(CancellationToken.None);
        await b.LoadHistoryFromDiskAsync();
        await a.ClearHistoryCommand.ExecuteAsync(null);
        b.AddHistoryItem(new() { Url = "new" });
        await b.FlushForCloseAsync(CancellationToken.None);
        Assert.Equal("new", Assert.Single(await _persistence.LoadHistoryAsync()).Url);
    }

    [Fact]
    public async Task Editing_a_description_preserves_new_live_variables_and_user_changes_win()
    {
        var main = Shell();
        var c = new CollectionModel { Name = "fixture" };
        c.SetVariable("live", "1");
        c.SetVariable("edited", "1");
        c.SetVariable("removed", "1");
        await main.Collections.AddCollectionAsync(c);
        var before = c.Clone();
        var edit = c.Clone();
        edit.Description = "description";
        edit.SetVariable("edited", "user");
        c.SetVariable("edited", "script");
        c.SetVariable("live", "2");
        c.SetVariable("added", "3");
        c.Variables.RemoveKey("removed");
        Assert.True(await main.Collections.ApplyEditAsync(c, edit, before));
        var variables = Assert.Single(await _collections.LoadAllAsync()).EnabledVariables();
        Assert.Equal("user", variables["edited"]);
        Assert.Equal("2", variables["live"]);
        Assert.Equal("3", variables["added"]);
        Assert.False(variables.ContainsKey("removed"));
    }

    [Fact]
    public async Task Partial_library_reads_do_not_detach_tabs_and_retry_recovers()
    {
        var saved = new SavedRequest { Name = "request" };
        var item = new CollectionItem { Name = "item", Request = new() };
        var c = new CollectionModel { Name = "collection", Items = [item] };
        await _library.SaveAsync(saved);
        await _collections.SaveAsync(c);
        var main = Shell();
        var first = main.SelectedTab!;
        first.LoadSavedRequest(saved);
        main.NewRequestCommand.Execute(null);
        var second = main.SelectedTab!;
        second.LoadCollectionItem(c, item);

        using (File.Open(FilePath($"requests/{saved.Id}.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        using (File.Open(FilePath($"collections/{c.Id}.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsAsync<IOException>(main.LoadSavedRequestsFromDiskAsync);
            await Assert.ThrowsAsync<IOException>(main.Collections.LoadFromDiskAsync);
            main.RelinkTabsToSavedRequests();
            main.RelinkTabsToCollections();
            await first.SaveCurrentRequestAsync();
            await second.SaveCurrentRequestAsync();
            Assert.Empty(main.SavedRequests);
            Assert.Equal(saved.Id, first.ActiveSavedRequestId);
            Assert.Equal(item.Id, second.ActiveCollectionItemId);
        }
        await main.LoadSavedRequestsFromDiskAsync();
        await main.Collections.LoadFromDiskAsync();
        main.RelinkTabsToSavedRequests();
        main.RelinkTabsToCollections();
        Assert.Equal(saved.Id, Assert.Single(main.SavedRequests).Id);
        Assert.Equal(c.Id, Assert.Single(main.Collections.Roots).Collection.Id);
    }

    [Fact]
    public async Task History_replay_keeps_folder_scripts_but_saving_standalone_detaches_the_scope()
    {
        var main = Shell();
        await main.Environments.LoadFromDiskAsync();
        var item = new CollectionItem { Name = "item", Request = new() { Url = "https://example.test" } };
        var c = new CollectionModel { Items = [new() { PreRequestScript = "throw new Error('folder ran');", Items = [item] }] };
        await main.Collections.AddCollectionAsync(c);
        main.SelectedTab!.LoadCollectionItem(c, item);
        main.LoadHistoryItemCommand.Execute(new HistoryItem
        {
            Url = item.Request.Url, CollectionId = c.Id, CollectionItemId = item.Id,
            RequestSnapshot = _persistence.SerializeRequest(item.Request)
        });
        var replay = main.SelectedTab!;
        Assert.Null(replay.ActiveCollectionItemId);
        Assert.Equal(item.Id, replay.CollectionContextItemId);
        await _session.SaveAsync(new() { Tabs = [replay.ToDraft()] });
        replay.ApplyDraft((await _session.LoadAsync())!.Tabs.Single());
        await replay.SendCommand.ExecuteAsync(null);
        Assert.Contains("folder ran", replay.ScriptError);
        await replay.SaveCurrentRequestAsync();
        Assert.NotNull(replay.ActiveSavedRequestId);
        Assert.Null(replay.ActiveCollectionId);
        Assert.Null(replay.CollectionContextItemId);
    }

    [Fact]
    public async Task First_saved_row_notifies_bindings_when_request_changes()
    {
        var main = Shell();
        var saved = new SavedRequest { Name = "first", Request = new() { Url = "https://example.test/original" } };
        main.SavedRequests.Add(saved);
        var tab = main.SelectedTab!;
        tab.LoadSavedRequest(saved);
        tab.RequestUrl = "https://example.test/changed";
        tab.SelectedMethod = HttpMethodType.PATCH;
        await Assert.PropertyChangedAsync(saved, nameof(SavedRequest.Request), () => tab.SaveCurrentRequestAsync());
        Assert.Same(saved, main.SavedRequests[0]);
        Assert.Equal(tab.RequestUrl, saved.Request.Url);
        Assert.Equal(tab.SelectedMethod, saved.Request.Method);
    }

    [Fact]
    public async Task Smart_open_preserves_dirty_options_and_session_preserves_unfinished_rows()
    {
        var main = Shell();
        var tab = main.SelectedTab!;
        tab.RequestFollowRedirects = false;
        main.LoadSavedRequestCommand.Execute(new SavedRequest());
        Assert.NotSame(tab, main.SelectedTab);
        tab.RequestTimeoutText = "abc";
        tab.RequestHeaders[0].Value = "draft header";
        tab.QueryParams[0].Value = "draft param";
        tab.FormFields[0].Value = "draft field";
        await _session.SaveAsync(new() { Tabs = [tab.ToDraft()] });
        var restored = Shell().SelectedTab!;
        restored.ApplyDraft((await _session.LoadAsync())!.Tabs.Single());
        Assert.False(restored.RequestFollowRedirects);
        Assert.Equal("abc", restored.RequestTimeoutText);
        Assert.False(restored.ValidateTimeout());
        restored.RequestTimeoutText = "45";
        Assert.True(restored.ValidateTimeout());
        Assert.Equal(45, restored.BuildRequestModel().TimeoutSeconds);
        Assert.Equal("draft header", restored.RequestHeaders.Single().Value);
        Assert.Equal("draft param", restored.QueryParams.Single().Value);
        Assert.Equal("draft field", restored.FormFields.Single().Value);
        Assert.Empty(restored.BuildRequestModel().Headers);
    }

    [Fact]
    public async Task Concurrent_completions_do_not_change_the_pending_snapshot_during_close()
    {
        var main = Shell();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writes = Enumerable.Range(0, 256)
            .Select(async _ => await release.Task)
            .Select(main.TrackWrite).ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        release.SetResult();
        await main.FlushForCloseAsync(timeout.Token);
        await Task.WhenAll(writes).WaitAsync(timeout.Token);
    }

    [Fact]
    public async Task Closing_waits_for_pending_writes_and_supports_a_bounded_wait()
    {
        var main = Shell();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = main.TrackWrite(gate.Task);
        using var stop = new CancellationTokenSource();
        var blocked = main.FlushForCloseAsync(stop.Token);
        Assert.False(blocked.IsCompleted);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
        var drain = main.FlushForCloseAsync(CancellationToken.None);
        Assert.False(drain.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(write, drain).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
