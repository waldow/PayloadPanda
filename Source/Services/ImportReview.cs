using System.Text;
using PayloadPanda.Models;

namespace PayloadPanda.Services;

/// <summary>Inspect imported content before it can reach an editor, persistence or a send.</summary>
public sealed class ImportReview
{
    private readonly StringBuilder _preview = new();
    private readonly List<Action> _remove = [];

    public string Preview => _preview.ToString();
    public bool NeedsReview => _remove.Count > 0;

    public ImportReview(RequestModel request) => Inspect(request, request.Url);

    public ImportReview(CollectionModel collection)
    {
        Add(collection.Name, "Pre-request", collection.PreRequestScript, () => collection.PreRequestScript = "");
        Add(collection.Name, "Tests", collection.TestScript, () => collection.TestScript = "");
        InspectItems(collection.Items, collection.Name);
    }

    private void InspectItems(IEnumerable<CollectionItem> items, string parent)
    {
        foreach (var item in items)
        {
            var label = $"{parent} / {item.Name}";
            Add(label, "Pre-request", item.PreRequestScript, () => item.PreRequestScript = "");
            Add(label, "Tests", item.TestScript, () => item.TestScript = "");
            if (item.Request is { } request)
                Inspect(request, label);
            InspectItems(item.Items, label);
        }
    }

    private void Inspect(RequestModel request, string label)
    {
        Add(label, "Pre-request", request.PreRequestScript, () => request.PreRequestScript = "");
        Add(label, "Tests", request.TestScript, () => request.TestScript = "");
        Add(label, "Binary file", request.BinaryFilePath, () => request.BinaryFilePath = "");
        foreach (var field in request.FormFields)
            Add(label, $"File for {field.Key}", field.FilePath, () => field.FilePath = "");
    }

    private void Add(string label, string kind, string content, Action remove)
    {
        if (string.IsNullOrWhiteSpace(content)) return;
        _preview.AppendLine($"{label}   ·   {kind}").AppendLine(content).AppendLine();
        _remove.Add(remove);
    }

    public void RemoveScriptsAndPaths()
    {
        foreach (var remove in _remove) remove();
    }
}
