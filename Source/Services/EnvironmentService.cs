using System.IO;
using System.Text.Json;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

/// <summary>
/// Environments as one JSON file each under <c>environments/</c>, and the globals as
/// <c>globals.json</c>. Values of variables marked secret are DPAPI-encrypted on disk.
/// </summary>
public class EnvironmentService
{
    private static string EnvironmentsFolder
    {
        get
        {
            var folder = Path.Combine(AppPaths.DataFolder, "environments");
            Directory.CreateDirectory(folder);
            return folder;
        }
    }

    private static string GlobalsFilePath => Path.Combine(AppPaths.DataFolder, "globals.json");

    private static string FilePath(Guid id) => Path.Combine(EnvironmentsFolder, $"{id}.json");

    public Task SaveAsync(EnvironmentModel environment) => WriteAsync(environment, FilePath(environment.Id));

    public bool GlobalsUnavailable { get; private set; }

    public Task SaveGlobalsAsync(EnvironmentModel globals) => GlobalsUnavailable
        ? Task.FromException(new IOException("Globals could not be loaded. The original file was preserved."))
        : WriteAsync(globals, GlobalsFilePath);

    private static async Task WriteAsync(EnvironmentModel environment, string path)
    {
        environment.ModifiedAt = DateTime.Now;
        var json = JsonSerializer.Serialize(BuildEncryptedCopy(environment), JsonDefaults.Write);
        await AtomicFile.WriteAllTextAsync(path, json).ConfigureAwait(false);
    }

    // Commit the dialog as a batch. Keep each replaced or removed file until the
    // entire batch succeeds, so a failed save leaves the editable originals intact.
    internal void SaveEdits(EnvironmentModel globals, IReadOnlyList<EnvironmentModel> environments, IEnumerable<Guid> removed)
    {
        var changes = new List<(string Path, EnvironmentModel? Value)>();
        if (!GlobalsUnavailable)
            changes.Add((GlobalsFilePath, globals));
        else if (globals.Variables.Count != 0)
            throw new IOException("Globals are unavailable. Restore globals.json and restart before editing them.");
        changes.AddRange(environments.Select(e => (FilePath(e.Id), (EnvironmentModel?)e)));
        changes.AddRange(removed.Select(id => (FilePath(id), (EnvironmentModel?)null)));

        var suffix = "." + Guid.NewGuid().ToString("N");
        var committed = new Stack<(string Path, bool HadOriginal)>();
        try
        {
            foreach (var (path, value) in changes)
            {
                if (value is not null)
                {
                    value.ModifiedAt = DateTime.Now;
                    File.WriteAllText(path + suffix + ".tmp", JsonSerializer.Serialize(BuildEncryptedCopy(value), JsonDefaults.Write));
                }
            }
            foreach (var (path, value) in changes)
            {
                var backup = path + suffix + ".bak";
                bool existed = File.Exists(path);
                if (value is null)
                {
                    if (!existed) continue;
                    File.Move(path, backup);
                }
                else if (existed)
                    File.Replace(path + suffix + ".tmp", path, backup);
                else
                    File.Move(path + suffix + ".tmp", path);
                committed.Push((path, existed));
            }
        }
        catch (Exception commitError)
        {
            var errors = new List<Exception> { commitError };
            while (committed.TryPop(out var change))
            {
                try
                {
                    if (change.HadOriginal)
                        File.Move(change.Path + suffix + ".bak", change.Path, overwrite: true);
                    else
                        File.Delete(change.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add(ex);
                }
            }
            if (errors.Count > 1)
                throw new IOException($"Some changes could not be rolled back. Recovery copies have the suffix {suffix}.bak in the data folder.",
                    new AggregateException(errors));
            throw;
        }
        finally
        {
            foreach (var (path, _) in changes)
                AtomicFile.TryDelete(path + suffix + ".tmp");
        }
        foreach (var (path, _) in changes)
            AtomicFile.TryDelete(path + suffix + ".bak");
    }

    public Task<List<EnvironmentModel>> LoadAllAsync() => Task.Run(() =>
    {
        var results = new List<EnvironmentModel>();
        foreach (var file in Directory.EnumerateFiles(EnvironmentsFolder, "*.json"))
        {
            if (Read(file) is { } environment)
                results.Add(environment);
        }
        return results.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    });

    public Task<EnvironmentModel> LoadGlobalsAsync() => Task.Run(() =>
    {
        GlobalsUnavailable = true;
        try
        {
            var globals = ReadModel(GlobalsFilePath);
            globals.Name = "Globals";
            GlobalsUnavailable = false;
            return globals;
        }
        catch (FileNotFoundException)
        {
            GlobalsUnavailable = false;
            return new EnvironmentModel { Name = "Globals" };
        }
    });

    public void Delete(Guid id)
    {
        var path = Path.Combine(EnvironmentsFolder, $"{id}.json");
        if (File.Exists(path))
            File.Delete(path);
    }

    private static EnvironmentModel ReadModel(string file)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(file));
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.EnumerateObject()
                .Any(p => p.Name.Equals("variables", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Array))
            throw new JsonException("Expected an array of variables.");
        var environment = doc.RootElement.Deserialize<EnvironmentModel>(JsonDefaults.Read)!;
        environment.Normalize();
        environment.SecretsUnreadable = !UnprotectInPlace(environment);
        return environment;
    }

    private static EnvironmentModel? Read(string file)
    {
        try
        {
            return ReadModel(file);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // One corrupt or locked file must not hide the others.
            ErrorLog.Write($"Load environment {Path.GetFileName(file)}", ex);
            return null;
        }
    }

    // The caller's environment is live in the UI, so encryption works on a copy.
    internal static EnvironmentModel BuildEncryptedCopy(EnvironmentModel environment)
    {
        var copy = environment.Clone();
        foreach (var variable in copy.Variables)
            variable.Value = SecretProtector.ForStorage(variable.Value, variable.UnreadableValue, variable.IsSecret);
        return copy;
    }

    /// <returns>False when a secret couldn't be decrypted (it is left empty).</returns>
    internal static bool UnprotectInPlace(EnvironmentModel environment)
    {
        var ok = true;
        foreach (var variable in environment.Variables)
        {
            variable.Value = SecretProtector.ReadStored(variable.Value, out variable.UnreadableValue);
            ok &= variable.UnreadableValue is null;
        }
        return ok;
    }
}
