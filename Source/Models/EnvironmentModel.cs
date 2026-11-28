using System.Text.Json.Serialization;

namespace PayloadPanda.Models;

/// <summary>
/// A named set of variables (stg, prod, local…). One environment is active at a time and
/// applies to every request; its values win over a collection's. The globals — always on,
/// underneath everything — are stored as one of these too.
/// </summary>
public class EnvironmentModel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime ModifiedAt { get; set; } = DateTime.Now;
    public List<CollectionVariable> Variables { get; set; } = [];

    /// <summary>Set on load when a stored secret couldn't be decrypted (left empty). Not persisted.</summary>
    [JsonIgnore]
    public bool SecretsUnreadable { get; set; }

    public void Normalize()
    {
        Name ??= string.Empty;
        Variables = Variables.Normalized();
    }

    public Dictionary<string, string> EnabledVariables() => Variables.EnabledMap();

    // Scripts can finish while the editor is open. Keep their changes for keys the user
    // left alone. Explicit edits win conflicts on the same key, including duplicate rows.
    internal void MergeUneditedVariables(EnvironmentModel original, EnvironmentModel live)
    {
        var before = original.Variables.ToLookup(v => v.Key.Trim());
        var current = live.Variables.ToLookup(v => v.Key.Trim());
        var edited = Variables.ToLookup(v => v.Key.Trim());
        foreach (var key in before.Select(g => g.Key).Union(current.Select(g => g.Key)))
        {
            if (EqualRows(before[key], current[key]) || !EqualRows(before[key], edited[key]))
                continue;

            var index = Variables.FindIndex(v => v.Key.Trim() == key);
            Variables.RemoveKey(key);
            Variables.InsertRange(index < 0 ? Variables.Count : index, current[key].Select(v => v.Clone()));
        }

        static bool EqualRows(IEnumerable<CollectionVariable> left, IEnumerable<CollectionVariable> right) =>
            left.Select(v => (v.Value, v.IsSecret, v.IsEnabled)).SequenceEqual(right.Select(v => (v.Value, v.IsSecret, v.IsEnabled)));
    }

    public EnvironmentModel Clone()
    {
        var clone = (EnvironmentModel)MemberwiseClone();
        clone.Variables = Variables.Select(v => v.Clone()).ToList();
        return clone;
    }
}
