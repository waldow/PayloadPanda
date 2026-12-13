using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

/// <summary>
/// One JSON file per collection under <c>collections/</c> in the data folder. Request
/// credentials and variables marked secret are DPAPI-encrypted on disk, as for saved requests.
/// </summary>
public class CollectionService
{
    private static string CollectionsFolder
    {
        get
        {
            var folder = Path.Combine(AppPaths.DataFolder, "collections");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    private static string FilePath(Guid id) => Path.Combine(CollectionsFolder, $"{id}.json");

    // Enqueue on the caller's thread before scheduling encryption/serialization.
    // A later delete uses the same queue, including saves started by a script.
    private sealed class WriteState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public bool Deleted;
    }

    private readonly ConcurrentDictionary<Guid, WriteState> _writes = new();
    public IReadOnlyList<string> UnavailableFiles { get; private set; } = [];

    public Task SaveAsync(CollectionModel collection)
    {
        collection.ModifiedAt = DateTime.Now;
        var snapshot = collection.Clone();
        return QueueAsync(snapshot.Id, () => WriteSnapshotAsync(snapshot));
    }

    protected virtual Task WriteSnapshotAsync(CollectionModel snapshot)
    {
        var json = JsonSerializer.Serialize(BuildEncryptedCopy(snapshot), JsonDefaults.Write);
        return AtomicFile.WriteAllTextAsync(FilePath(snapshot.Id), json);
    }

    public Task DeleteAsync(Guid id) => QueueAsync(id, () =>
    {
        File.Delete(FilePath(id));
        return Task.CompletedTask;
    }, deleting: true);

    private async Task QueueAsync(Guid id, Func<Task> action, bool deleting = false)
    {
        var state = _writes.GetOrAdd(id, _ => new WriteState());
        await state.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state.Deleted)
                throw new IOException("This collection was deleted.");
            await Task.Run(action).ConfigureAwait(false);
            state.Deleted = deleting;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public Task<List<CollectionModel>> LoadAllAsync() => Task.Run(LoadAll);

    private List<CollectionModel> LoadAll()
    {
        var results = new List<CollectionModel>();
        var failures = new List<string>();
        foreach (var file in Directory.EnumerateFiles(CollectionsFolder, "*.json"))
        {
            try
            {
                var collection = JsonSerializer.Deserialize<CollectionModel>(File.ReadAllText(file), JsonDefaults.Read);
                if (collection is null)
                    throw new JsonException("Expected a collection.");

                if (Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var fileId) && fileId != collection.Id)
                    throw new JsonException("The collection ID does not match the file name.");
                collection.Normalize();
                collection.SecretsUnreadable = !UnprotectInPlace(collection);
                results.Add(collection);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                // One corrupt or locked file must not hide the other collections.
                failures.Add(Path.GetFileName(file));
                ErrorLog.Write($"Load collection {Path.GetFileName(file)}", ex);
            }
        }

        UnavailableFiles = failures;
        return results.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // The caller's collection is live in the UI, so encryption works on a copy.
    internal static CollectionModel BuildEncryptedCopy(CollectionModel collection)
    {
        var copy = collection.Clone();
        foreach (var variable in copy.Variables)
            variable.Value = SecretProtector.ForStorage(variable.Value, variable.UnreadableValue, variable.IsSecret);
        foreach (var item in copy.AllItems().Where(i => i.Request is not null))
            item.Request = RequestSecrets.ProtectClone(item.Request!);
        return copy;
    }

    /// <returns>False when a secret couldn't be decrypted (it is left empty).</returns>
    internal static bool UnprotectInPlace(CollectionModel collection)
    {
        var ok = true;
        // Values without the DPAPI prefix pass through, so every variable can be checked.
        foreach (var variable in collection.Variables)
        {
            variable.Value = SecretProtector.ReadStored(variable.Value, out variable.UnreadableValue);
            ok &= variable.UnreadableValue is null;
        }
        foreach (var item in collection.AllItems().Where(i => i.Request is not null))
        {
            if (!RequestSecrets.UnprotectInPlace(item.Request!))
                ok = false;
        }
        return ok;
    }
}
