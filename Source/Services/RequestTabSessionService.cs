using System.IO;
using System.Text.Json;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

public class RequestTabSessionService
{
    private static string SessionFilePath => Path.Combine(AppPaths.DataFolder, "tabs.json");

    private readonly SemaphoreSlim _saveGate = new(1, 1);

    public async Task SaveAsync(RequestTabSession session)
    {
        // Take a place in the queue before dispatching the expensive work.
        await _saveGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => WriteSessionAsync(session)).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static async Task WriteSessionAsync(RequestTabSession session)
    {
        var encrypted = new RequestTabSession
        {
            SelectedIndex = session.SelectedIndex,
            Tabs = session.Tabs.Select(tab => new RequestTabDraft
            {
                Id = tab.Id,
                SavedRequestId = tab.SavedRequestId,
                CollectionId = tab.CollectionId,
                CollectionItemId = tab.CollectionItemId,
                CollectionContextItemId = tab.CollectionContextItemId,
                ActiveRequestName = tab.ActiveRequestName,
                RequestMode = tab.RequestMode,
                InvalidTimeoutText = tab.InvalidTimeoutText,
                SelectedRequestTabIndex = tab.SelectedRequestTabIndex,
                SelectedResponseTabIndex = tab.SelectedResponseTabIndex,
                IsDirty = tab.IsDirty,
                Request = RequestSecrets.ProtectClone(tab.Request)
            }).ToList()
        };

        var json = JsonSerializer.Serialize(encrypted, JsonDefaults.Write);
        await AtomicFile.WriteAllTextAsync(SessionFilePath, json).ConfigureAwait(false);
    }

    public async Task<RequestTabSession?> LoadAsync()
    {
        try
        {
            var json = await File.ReadAllTextAsync(SessionFilePath).ConfigureAwait(false);
            var session = JsonSerializer.Deserialize<RequestTabSession>(json, JsonDefaults.Read);
            if (session?.Tabs is null)
                throw new JsonException("Expected a tab session containing a list of tabs.");

            if (session.Tabs.Any(tab => tab?.Request is null))
                throw new JsonException("A saved tab is missing its request.");
            foreach (var tab in session.Tabs)
            {
                tab.Request.Normalize();
                tab.SecretsUnreadable = !RequestSecrets.UnprotectInPlace(tab.Request);
            }

            return session;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }
}
