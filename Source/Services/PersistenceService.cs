using System.Diagnostics;
using System.IO;
using System.Text.Json;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

public class PersistenceService
{
    private string? _customHistoryFilePath;

    // History is saved fire-and-forget after every send as a read-merge-write;
    // serialize those so rapid sends can't interleave.
    private readonly SemaphoreSlim _historyWriteLock = new(1, 1);

    private static string DefaultHistoryFilePath => Path.Combine(AppPaths.DataFolder, "history.json");
    private static string SettingsFilePath => Path.Combine(AppPaths.DataFolder, "settings.json");

    public string EffectiveHistoryFilePath =>
        !string.IsNullOrWhiteSpace(_customHistoryFilePath) ? _customHistoryFilePath : DefaultHistoryFilePath;

    public void SetHistoryFilePath(string? path)
    {
        _customHistoryFilePath = path;

        // Ensure the parent directory exists for custom paths. Best-effort: an unreachable
        // drive must not break settings loading — the history write fails later instead.
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
        }
    }

    // ==================== Settings ====================

    public async Task SaveSettingsAsync(SettingsModel settings)
    {
        var forDisk = settings.Clone();
        forDisk.OpenAiApiKey = SecretProtector.ForStorage(forDisk.OpenAiApiKey, forDisk.UnreadableApiKey);
        var json = JsonSerializer.Serialize(forDisk, JsonDefaults.Write);
        await AtomicFile.WriteAllTextAsync(SettingsFilePath, json);
    }

    public async Task<SettingsModel> LoadSettingsAsync()
    {
        try
        {
            var json = await File.ReadAllTextAsync(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<SettingsModel>(json, JsonDefaults.Read)
                ?? throw new JsonException("Expected a settings object.");
            settings.OpenAiApiKey = SecretProtector.ReadStored(settings.OpenAiApiKey, out settings.UnreadableApiKey);
            settings.Normalize();
            return settings;
        }
        catch (FileNotFoundException)
        {
            return new SettingsModel();
        }
    }

    // ==================== Requests ====================

    public async Task SaveRequestAsync(RequestModel request, string filePath)
    {
        var json = JsonSerializer.Serialize(request, JsonDefaults.Write);
        await AtomicFile.WriteAllTextAsync(filePath, json);
    }

    public async Task<RequestModel?> LoadRequestAsync(string filePath)
    {
        if (!File.Exists(filePath))
            return null;

        var json = await File.ReadAllTextAsync(filePath);
        var request = JsonSerializer.Deserialize<RequestModel>(json, JsonDefaults.Read);
        request?.Normalize();
        return request;
    }

    // ==================== History ====================

    /// <param name="history">New entries, or the initial contents when switching to a new file.</param>
    /// <param name="maxItems">Cap applied after merging; 0 means unlimited.</param>
    /// <param name="mergeWithDisk">
    /// Keep entries another app instance (or another machine sharing the file) wrote in the
    /// meantime, instead of overwriting them. False only for "Clear History".
    /// </param>
    public async Task SaveHistoryAsync(IReadOnlyList<HistoryItem> history, int maxItems, bool mergeWithDisk = true)
    {
        var path = Path.GetFullPath(EffectiveHistoryFilePath);
        await _historyWriteLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Keep the lock acquisition and JSON processing off the dispatcher, even for a new file.
            await Task.Run(async () =>
            {
                using var lease = await LockHistoryFileAsync(path).ConfigureAwait(false);
                var onDisk = await ReadHistoryFileAsync(path).ConfigureAwait(false);
                var additions = history.Where(item => !string.Equals(item.PersistedPath, path, StringComparison.OrdinalIgnoreCase));
                var toWrite = mergeWithDisk ? MergeHistory(additions, onDisk, maxItems) : history;
                var json = JsonSerializer.Serialize(toWrite, JsonDefaults.Write);
                await AtomicFile.WriteAllTextAsync(path, json).ConfigureAwait(false);
                foreach (var item in history)
                    item.PersistedPath = path;
            }).ConfigureAwait(false);
        }
        finally
        {
            _historyWriteLock.Release();
        }
    }

    // Keep the lock file in place. Deleting it on release can split queued writers
    // across two files on a filesystem that permits unlinking open handles.
    private static async Task<FileStream> LockHistoryFileAsync(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35 && elapsed.Elapsed < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(40).ConfigureAwait(false);
            }
        }
    }

    public async Task<List<HistoryItem>> LoadHistoryAsync()
    {
        var path = Path.GetFullPath(EffectiveHistoryFilePath);
        var items = await ReadHistoryFileAsync(path).ConfigureAwait(false);
        foreach (var item in items)
            item.PersistedPath = path;
        return items;
    }

    // Union of both lists, newest first, trimmed to maxItems. Entries are matched on
    // their content (instant, method, URL, status) since history items carry no id.
    internal static List<HistoryItem> MergeHistory(
        IEnumerable<HistoryItem> inMemory, IEnumerable<HistoryItem> onDisk, int maxItems)
    {
        var merged = inMemory
            .Concat(onDisk)
            .DistinctBy(i => (i.Timestamp.ToUniversalTime().Ticks, i.Method, i.Url, i.StatusCode))
            .OrderByDescending(i => i.Timestamp.ToUniversalTime());

        return (maxItems > 0 ? merged.Take(maxItems) : merged).ToList();
    }

    private static async Task<List<HistoryItem>> ReadHistoryFileAsync(string path)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);
            var items = await JsonSerializer.DeserializeAsync<List<HistoryItem>>(stream, JsonDefaults.Read).ConfigureAwait(false)
                ?? throw new JsonException("Expected a history array.");
            if (items.Any(item => item?.Url is null))
                throw new JsonException("A history entry is missing its URL.");
            return items;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
    }

    // ==================== Serialization Helpers ====================

    // Used for history snapshots. The sensitive fields are DPAPI-encrypted before write
    // and decrypted after read. File export/import goes through SaveRequestAsync/
    // LoadRequestAsync, which stay plaintext so users can share request JSON.
    public string SerializeRequest(RequestModel request)
    {
        var protectedClone = RequestSecrets.ProtectClone(request);
        return JsonSerializer.Serialize(protectedClone, JsonDefaults.Write);
    }

    /// <summary>Body text beyond this many characters is left out of a history snapshot.</summary>
    public const int MaxHistoryBodyChars = 256 * 1024;

    /// <summary>
    /// <see cref="SerializeRequest"/> for a history entry. The whole history file is read
    /// and rewritten on every send, so a very large body text is left out of the snapshot
    /// (<paramref name="bodyOmitted"/>) rather than stored once per send.
    /// </summary>
    public string SerializeHistorySnapshot(RequestModel request, out bool bodyOmitted)
    {
        long total = request.BodyText.Length;
        foreach (var field in request.FormFields)
            total += (long)field.Key.Length + field.Value.Length + field.ContentType.Length;
        bodyOmitted = total > MaxHistoryBodyChars;
        if (bodyOmitted)
        {
            request = request.Clone();
            request.BodyText = string.Empty;
            request.UnreadableBody = null;
            request.FormFields.Clear();
        }
        return SerializeRequest(request);
    }

    /// <param name="secretsReadable">
    /// False when the snapshot holds secrets this Windows user can't decrypt — typically a
    /// history file shared from another machine. Those fields come back empty.
    /// </param>
    public RequestModel? DeserializeRequest(string json, out bool secretsReadable)
    {
        secretsReadable = true;
        try
        {
            var request = JsonSerializer.Deserialize<RequestModel>(json, JsonDefaults.Read);
            if (request is null) return null;

            request.Normalize();
            secretsReadable = RequestSecrets.UnprotectInPlace(request);
            return request;
        }
        catch (JsonException)
        {
            // Malformed history snapshots load as "nothing" instead of crashing.
            return null;
        }
    }
}
