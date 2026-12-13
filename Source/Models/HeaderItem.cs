using CommunityToolkit.Mvvm.ComponentModel;

namespace PayloadPanda.Models;

public partial class HeaderItem : ObservableObject
{
    [ObservableProperty]
    private string _key = string.Empty;

    [ObservableProperty]
    private string _value = string.Empty;

    internal string? UnreadableValue;
    partial void OnValueChanged(string value) => UnreadableValue = null;

    [ObservableProperty]
    private bool _isEnabled = true;
}
