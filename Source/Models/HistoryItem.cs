namespace PayloadPanda.Models;

public class HistoryItem
{
    // A snapshot already read from this file is not an append. Another writer
    // may have cleared it since this instance loaded its history.
    internal string? PersistedPath;
    [System.Text.Json.Serialization.JsonRequired]
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public HttpMethodType Method { get; set; }
    [System.Text.Json.Serialization.JsonRequired]
    public string Url { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public TimeSpan Duration { get; set; }
    public string RequestSnapshot { get; set; } = string.Empty;

    /// <summary>True when the body text was too large to keep in the snapshot (it is empty there).</summary>
    public bool BodyOmitted { get; set; }
    public Guid? SavedRequestId { get; set; }
    public string? SavedRequestName { get; set; }

    // The collection (and the request in it) the entry was sent from, so reloading it
    // gets the same variables and scripts.
    public Guid? CollectionId { get; set; }
    public Guid? CollectionItemId { get; set; }
}
