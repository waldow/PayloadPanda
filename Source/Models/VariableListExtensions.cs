namespace PayloadPanda.Models;

/// <summary>What collections, environments and globals all do with their variable lists.</summary>
public static class VariableListExtensions
{
    /// <summary>The enabled variables as a lookup; a later duplicate key wins, as in Postman.</summary>
    public static Dictionary<string, string> EnabledMap(this IEnumerable<CollectionVariable> variables)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var variable in variables.Where(v => v.IsEnabled && !string.IsNullOrWhiteSpace(v.Key)))
            map[variable.Key.Trim()] = variable.Value;
        return map;
    }

    /// <summary>Sets an existing variable (re-enabling it) or adds a new one.</summary>
    /// <returns>The variable that now holds the value, and whether it was just added.</returns>
    public static (CollectionVariable Variable, bool Added) SetValue(this List<CollectionVariable> variables, string key, string value)
    {
        var existing = variables.LastOrDefault(v => v.Key.Trim() == key);
        if (existing is null)
        {
            var added = new CollectionVariable { Key = key, Value = value };
            variables.Add(added);
            return (added, true);
        }

        existing.Value = value;
        existing.UnreadableValue = null;
        existing.IsEnabled = true;
        return (existing, false);
    }

    public static void RemoveKey(this List<CollectionVariable> variables, string key) =>
        variables.RemoveAll(v => v.Key.Trim() == key);

    // Scripts can finish while the editor is open. Keep their changes for keys the user
    // left alone. Explicit edits win conflicts on the same key, including duplicate rows.
    internal static void MergeUneditedVariables(this List<CollectionVariable> rows,
        IEnumerable<CollectionVariable> original, IEnumerable<CollectionVariable> live)
    {
        var before = original.ToLookup(v => v.Key.Trim());
        var current = live.ToLookup(v => v.Key.Trim());
        var edited = rows.ToLookup(v => v.Key.Trim());
        foreach (var key in before.Select(g => g.Key).Union(current.Select(g => g.Key)))
        {
            if (EqualRows(before[key], current[key]) || !EqualRows(before[key], edited[key]))
                continue;

            var index = rows.FindIndex(v => v.Key.Trim() == key);
            rows.RemoveKey(key);
            rows.InsertRange(index < 0 ? rows.Count : index, current[key].Select(v => v.Clone()));
        }

        static bool EqualRows(IEnumerable<CollectionVariable> left, IEnumerable<CollectionVariable> right) =>
            left.Select(v => (v.Value, v.IsSecret, v.IsEnabled)).SequenceEqual(right.Select(v => (v.Value, v.IsSecret, v.IsEnabled)));
    }

    /// <summary>Drops nulls and null fields left by a hand-edited file.</summary>
    public static List<CollectionVariable> Normalized(this List<CollectionVariable>? variables)
    {
        variables ??= [];
        variables.RemoveAll(v => v is null);
        foreach (var variable in variables)
        {
            variable.Key ??= string.Empty;
            variable.Value ??= string.Empty;
        }
        return variables;
    }
}
