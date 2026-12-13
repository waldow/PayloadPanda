using CommunityToolkit.Mvvm.ComponentModel;

namespace PayloadPanda.Models;

public partial class QueryParamItem : ObservableObject
{
    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _value = string.Empty;

    internal bool IsSecret { get; set; }
    internal bool KeyOnly { get; set; }
    internal string? UnreadableValue;
    partial void OnValueChanged(string value) => UnreadableValue = null;

    [ObservableProperty]
    private bool _isEnabled = true;
}
