using System.Text;
using System.Text.Json;
using PayloadPanda.Models;
using PayloadPanda.Services;
using PayloadPanda.Services.Scripting;

namespace PayloadPanda.Tests;

public class RequestBehaviorTests
{
    [Theory]
    [InlineData(HttpMethodType.PUT)]
    [InlineData(HttpMethodType.DELETE)]
    [InlineData(HttpMethodType.PATCH)]
    [InlineData(HttpMethodType.OPTIONS)]
    public void Explicit_curl_methods_can_switch_to_get_only_on_303(HttpMethodType method)
    {
        var request = new RequestModel { Url = "https://example.test", Method = method };
        foreach (var style in Enum.GetValues<CurlExportStyle>())
        {
            request.BodyMode = BodyMode.None;
            var empty = CurlExporter.Generate(request, style);
            Assert.Contains($"-X {method} --follow", empty.Command);
            Assert.DoesNotContain(" -L", empty.Command);
            Assert.Contains("8.16", empty.Warning);
            request.BodyMode = BodyMode.Json;
            request.BodyText = "{}";
            var body = CurlExporter.Generate(request, style);
            Assert.Contains("--follow --post301 --post302", body.Command);
            Assert.DoesNotContain("--post303", body.Command);
        }
    }

    [Fact]
    public void Empty_post_with_redirects_uses_curls_post_semantics_without_adding_a_content_type()
    {
        var request = new RequestModel { Url = "https://example.test", Method = HttpMethodType.POST };
        var cmd = CurlExporter.Generate(request, CurlExportStyle.Bash).Command;
        Assert.Contains(" -L ", cmd);
        Assert.Contains("--data-raw ''", cmd);
        Assert.Contains("-H 'Content-Type:'", cmd);
        Assert.DoesNotContain("-X", cmd);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Framing_cannot_be_set_through_headers_or_auth(bool viaAuth)
    {
        var model = new RequestModel { Url = "https://example.test", Method = HttpMethodType.POST, BodyMode = BodyMode.Raw, BodyText = "send" };
        if (viaAuth)
        {
            model.AuthMode = AuthMode.ApiKey;
            model.ApiKeyHeader = "Transfer-Encoding";
            model.ApiKeyValue = "chunked";
        }
        else
            model.Headers.Add(new() { Key = "transfer-encoding", Value = "chunked" });
        Assert.Throws<FormatException>(() => RequestComposer.Compose(model, true));
    }

    [Theory]
    [InlineData(200, false, "ok")]
    [InlineData(200, true, "")]
    [InlineData(204, false, "")]
    [InlineData(304, false, "")]
    [InlineData(101, false, "")]
    public void Trailing_bytes_are_excluded_from_the_response(int status, bool head, string expected)
    {
        var bytes = Encoding.ASCII.GetBytes($"HTTP/1.1 103 Early Hints\r\n\r\nHTTP/1.1 {status} Status\r\nContent-Length: 2\r\n\r\nokextra");
        var framer = new ResponseFramer(head);
        Assert.False(framer.IsComplete(bytes, 20));
        Assert.True(framer.IsComplete(bytes, bytes.Length));
        var response = RawSocketService.ParseResponse(bytes, new(), head);
        Assert.Equal(expected, response.Body);
        Assert.Equal(expected.Length, response.ResponseSize);
        Assert.Equal(Encoding.ASCII.GetBytes(expected), response.BodyBytes);
    }

    [Fact]
    public void Preflight_methods_are_case_sensitive_and_header_names_are_not()
    {
        var response = new ResponseModel
        {
            StatusCode = 204,
            Headers = [new("Access-Control-Allow-Origin", "*"), new("Access-Control-Allow-Methods", "put"),
                new("Access-Control-Allow-Headers", "X-Example")]
        };
        bool Passes() => CorsAnalyzer.Analyze("https://example.test", "PUT", "x-example", false, true, response).Passed;
        Assert.False(Passes());
        response.Headers[1] = new("Access-Control-Allow-Methods", "PUT");
        Assert.True(Passes());
    }

    [Fact]
    public void Async_assertions_and_skips_cannot_silently_pass()
    {
        var context = new ScriptContext { EventName = "test", Request = new("GET", "", [], "") };
        var result = ScriptRunner.Run(context, ["""
            pm.test("sync", () => pm.expect(1).to.equal(1));
            pm.test("async", async () => { await Promise.resolve(); pm.expect(1).to.equal(2); });
            pm.test("reject", () => Promise.reject(new Error("no")));
            pm.test.skip("later", () => {});
            """]);
        Assert.True(result.Succeeded, result.Error);
        Assert.Equal([true, false, false, false], result.Tests.Select(t => t.Passed));
        Assert.Contains("not supported", result.Tests[1].Error);
        Assert.True(result.Tests[3].Skipped);
    }

    [Theory]
    [InlineData(BodyMode.FormData)]
    [InlineData(BodyMode.FormUrlEncoded)]
    public void History_limits_aggregate_form_text_without_changing_the_live_request(BodyMode mode)
    {
        var model = new RequestModel { BodyMode = mode };
        for (var i = 0; i < 16; i++)
            model.FormFields.Add(new() { Key = "data", Value = new string('a', PersistenceService.MaxHistoryBodyChars / 16) });
        var snapshot = new PersistenceService().SerializeHistorySnapshot(model, out var omitted);
        Assert.True(omitted);
        Assert.True(snapshot.Length < 10000);
        Assert.Equal(16, model.FormFields.Count);
    }

    [Fact]
    public void Structured_queries_preserve_key_only_disabled_and_repeated_rows()
    {
        var collection = PostmanCollectionConverter.Import("""
            {"item":[{"request":{"url":{"protocol":"https","host":["example","test"],
              "query":[{"key":"q","value":"R&D+#"},{"key":"flag"},{"key":"q","value":"{{term}}"},
                       {"key":"empty","value":""},{"key":"off","value":"x","disabled":true}]}}}]}
            """).Collection;
        foreach (var c in new[] { collection, PostmanCollectionConverter.Import(PostmanCollectionConverter.Export(collection)).Collection })
        {
            var request = c.Items.Single().Request!;
            var (resolved, _) = VariableResolver.ResolveRequest(request, new Dictionary<string, string> { ["term"] = "a+b" });
            Assert.Equal("/?q=R%26D%2B%23&flag&q=a%2Bb&empty=", RequestComposer.BuildUri(resolved).PathAndQuery);
            Assert.False(request.QueryParams.Single(p => p.Key == "off").IsEnabled);
        }
    }

    [Fact]
    public void Safe_import_removes_inherited_and_local_scripts_and_all_file_references()
    {
        var c = new CollectionModel
        {
            PreRequestScript = "before()",
            Items = [new() { Name = "folder", TestScript = "after()", Items = [new() { Request = new()
            {
                Url = "https://example.test", TestScript = "check()", BinaryFilePath = "{{path}}",
                FormFields = [new() { Kind = FormFieldKind.File, FilePath = "a.bin" }, new() { FilePath = "hidden.bin" }]
            }}]}]
        };
        var review = new ImportReview(c);
        Assert.True(review.NeedsReview);
        foreach (var value in new[] { "before()", "after()", "check()", "{{path}}", "a.bin", "hidden.bin" })
            Assert.Contains(value, review.Preview);
        var request = c.Items[0].Items[0].Request!;
        Assert.True(new ImportReview(request).NeedsReview);
        review.RemoveScriptsAndPaths();
        Assert.False(new ImportReview(c).NeedsReview);
        Assert.Equal("https://example.test", request.Url);
    }
}

[Collection("Isolated data directory")]
public sealed class OrderedWriteTests : IDisposable
{
    private readonly TempFiles _files = new();
    private readonly string? _previous = Environment.GetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable);

    public OrderedWriteTests() => Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _files.PathFor(""));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, _previous);
        _files.Dispose();
    }

    private sealed class PausedCollectionService : CollectionService
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task WriteSnapshotAsync(CollectionModel snapshot)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await base.WriteSnapshotAsync(snapshot);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delayed_save_cannot_overwrite_a_later_change_or_deletion(bool delete)
    {
        var service = new PausedCollectionService();
        var model = new CollectionModel { Name = "old" };
        var first = service.SaveAsync(model);
        await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        model.Name = "new";
        var second = delete ? service.DeleteAsync(model.Id) : service.SaveAsync(model);
        Assert.False(second.IsCompleted);
        service.Resume.SetResult();
        await Task.WhenAll(first, second);
        var loaded = await service.LoadAllAsync();
        if (delete)
        {
            Assert.Empty(loaded);
            await Assert.ThrowsAsync<IOException>(() => service.SaveAsync(model));
        }
        else
            Assert.Equal("new", Assert.Single(loaded).Name);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{}")]
    [InlineData("null")]
    public async Task Unavailable_globals_are_preserved_on_editor_and_script_writes(string original)
    {
        var service = new EnvironmentService();
        var path = _files.PathFor("globals.json");
        await File.WriteAllTextAsync(path, original);
        await Assert.ThrowsAnyAsync<JsonException>(() => service.LoadGlobalsAsync());
        service.SaveEdits(new(), [new() { Name = "unrelated" }], []);
        await Assert.ThrowsAsync<IOException>(() => service.SaveGlobalsAsync(new()));
        Assert.Equal(original, await File.ReadAllTextAsync(path));
        Assert.Equal("unrelated", Assert.Single(await service.LoadAllAsync()).Name);
    }

    [Fact]
    public async Task A_stale_history_list_cannot_restore_entries_cleared_by_another_writer()
    {
        var first = new PersistenceService();
        var second = new PersistenceService();
        await first.SaveHistoryAsync([new() { Url = "old" }], 50);
        var stale = await second.LoadHistoryAsync();
        await first.SaveHistoryAsync([], 50, mergeWithDisk: false);
        await second.SaveHistoryAsync([new() { Url = "latest" }, .. stale], 50);
        Assert.Equal("latest", Assert.Single(await first.LoadHistoryAsync()).Url);
    }
}
