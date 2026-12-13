using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PayloadPanda.Models;
using PayloadPanda.Services;

namespace PayloadPanda.ViewModels;

/// <summary>An entry of the title bar's environment dropdown; <see cref="Id"/> is null for "No environment".</summary>
public sealed record EnvironmentChoice(Guid? Id, string Name)
{
    // What the dropdown shows and what screen readers announce.
    public override string ToString() => Name;
}

/// <summary>
/// The environments, the one that is active, and the globals. As with collections, the
/// operations take no dialogs so they can be driven without a UI; the command adds the window.
/// </summary>
public partial class EnvironmentsViewModel : ObservableObject
{
    private static readonly EnvironmentChoice s_none = new(null, "No environment");

    private readonly MainViewModel _owner;
    private readonly EnvironmentService _service;
    private bool _rebuildingChoices;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    public bool IsLoaded { get; private set; }
    public bool GlobalsUnavailable => _service.GlobalsUnavailable;

    public EnvironmentsViewModel(MainViewModel owner, EnvironmentService service)
    {
        _owner = owner;
        _service = service;
        Choices.Add(s_none);
        _selectedChoice = s_none;
    }

    public ObservableCollection<EnvironmentModel> Items { get; } = [];

    /// <summary>Always-on variables underneath every environment and collection.</summary>
    public EnvironmentModel Globals { get; private set; } = new() { Name = "Globals" };

    public ObservableCollection<EnvironmentChoice> Choices { get; }  = [];

    [ObservableProperty]
    private EnvironmentChoice? _selectedChoice;

    /// <summary>The environment whose variables apply to every request; null when none is selected.</summary>
    public EnvironmentModel? Active =>
        SelectedChoice?.Id is { } id ? Items.FirstOrDefault(e => e.Id == id) : null;

    /// <summary>Set when an operation couldn't be saved.</summary>
    public string LastError { get; private set; } = string.Empty;

    partial void OnSelectedChoiceChanged(EnvironmentChoice? value)
    {
        // While the list is rebuilt the dropdown briefly has no selection; that isn't a choice.
        if (_rebuildingChoices)
            return;

        _owner.RememberActiveEnvironment(value?.Id);
        RefreshTabs();
    }

    public async Task LoadFromDiskAsync()
    {
        Exception? globalsError = null;
        try
        {
            Globals = await _service.LoadGlobalsAsync();
        }
        catch (Exception ex) when (_service.GlobalsUnavailable)
        {
            globalsError = ex;
        }
        foreach (var environment in await _service.LoadAllAsync())
            Items.Add(environment);
        RebuildChoices(_owner.CurrentSettings.ActiveEnvironmentId);
        IsLoaded = true;
        ManageCommand.NotifyCanExecuteChanged();
        if (globalsError is not null)
            throw new System.IO.IOException($"Globals are unavailable and protected from writes. {globalsError.Message}", globalsError);
    }

    public void Activate(Guid? id) =>
        SelectedChoice = Choices.FirstOrDefault(c => c.Id == id) ?? s_none;

    // ==================== Operations ====================

    public async Task<bool> AddAsync(EnvironmentModel environment)
    {
        if (!await TrySaveAsync(environment, isGlobals: false))
            return false;

        Items.Add(environment);
        RebuildChoices(SelectedChoice?.Id);
        return true;
    }

    /// <summary>Adds the environment in a Postman file, or merges a Postman globals file into the globals.</summary>
    /// <exception cref="FormatException">The text isn't a Postman environment.</exception>
    public async Task<PostmanEnvironmentImportResult?> ImportJsonAsync(string json)
    {
        var result = PostmanEnvironmentConverter.Import(json);
        if (!result.IsGlobals)
            return await AddAsync(result.Environment) ? result : null;

        if (!await UpdateVariablesAsync(null, target => MergeInto(target, result.Environment)))
            return null;
        RefreshTabs();
        return result;
    }

    /// <summary>Same keys are overwritten, new ones added; nothing is removed.</summary>
    public static void MergeInto(EnvironmentModel target, EnvironmentModel source)
    {
        foreach (var incoming in source.Variables)
        {
            var (variable, _) = target.Variables.SetValue(incoming.Key.Trim(), incoming.Value);
            variable.IsEnabled = incoming.IsEnabled;
            variable.IsSecret |= incoming.IsSecret;
        }
    }

    /// <summary>Takes over the edited globals and environment list (as the Environments window returns them).</summary>
    public async Task<bool> ApplyEditsAsync(EnvironmentModel globals, IReadOnlyList<EnvironmentModel> environments,
        EnvironmentModel? originalGlobals = null, IReadOnlyDictionary<Guid, EnvironmentModel>? originals = null)
    {
        await _updateGate.WaitAsync();
        try
        {
            globals = globals.Clone();
            environments = environments.Select(e => e.Clone()).ToList();
            if (originalGlobals is not null)
                globals.MergeUneditedVariables(originalGlobals, Globals);
            foreach (var edited in environments)
            {
                if (originals is not null && originals.TryGetValue(edited.Id, out var original) &&
                    Items.FirstOrDefault(e => e.Id == edited.Id) is { } current)
                    edited.MergeUneditedVariables(original, current);
            }
            var kept = environments.Select(e => e.Id).ToHashSet();
            var removed = Items.Where(e => !kept.Contains(e.Id)).Select(e => e.Id).ToList();
            await _owner.TrackWrite(Task.Run(() => _service.SaveEdits(globals, environments, removed)));
            var activeId = SelectedChoice?.Id;
            globals.SecretsUnreadable = false;
            Globals = globals;
            Items.Clear();
            foreach (var environment in environments.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                environment.SecretsUnreadable = false;
                Items.Add(environment);
            }
            RebuildChoices(activeId);
            return true;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Save environments", ex);
            LastError = $"Could not save the environments: {ex.Message}";
            return false;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    // A null scope ID explicitly identifies globals. Resolve a request's captured ID
    // after any pending editor commit, even if the user has switched environments.
    internal async Task<bool> UpdateVariablesAsync(Guid? id, Action<EnvironmentModel> update)
    {
        await _updateGate.WaitAsync();
        try
        {
            var current = id is null ? Globals : Items.FirstOrDefault(e => e.Id == id);
            if (current is null)
            {
                LastError = "The environment was removed during the request.";
                return false;
            }
            var updated = current.Clone();
            update(updated);
            if (!await TrySaveAsync(updated, isGlobals: id is null))
                return false;
            current.Variables = updated.Variables;
            current.SecretsUnreadable = false;
            return true;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    private async Task<bool> TrySaveAsync(EnvironmentModel environment, bool isGlobals)
    {
        try
        {
            // The live model keeps changing on the UI thread; write a snapshot off it.
            var snapshot = environment.Clone();
            await _owner.TrackWrite(Task.Run(() => isGlobals ? _service.SaveGlobalsAsync(snapshot) : _service.SaveAsync(snapshot)));
            environment.SecretsUnreadable = false;
            return true;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Save environment", ex);
            LastError = $"Could not save \"{environment.Name}\": {ex.Message}";
            return false;
        }
    }

    // Keeps the dropdown in step with the list. A selection that no longer exists falls back to none.
    private void RebuildChoices(Guid? select)
    {
        _rebuildingChoices = true;
        Choices.Clear();
        Choices.Add(s_none);
        foreach (var environment in Items.OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            Choices.Add(new EnvironmentChoice(environment.Id, environment.Name));
        SelectedChoice = Choices.FirstOrDefault(c => c.Id == select) ?? s_none;
        _rebuildingChoices = false;

        OnPropertyChanged(nameof(SelectedChoice));
        if (SelectedChoice.Id != select)
            _owner.RememberActiveEnvironment(SelectedChoice.Id);
        // Tabs restored before the environments loaded still describe the old scopes.
        RefreshTabs();
    }

    private void RefreshTabs()
    {
        foreach (var tab in _owner.Tabs)
            tab.RefreshVariableScope();
    }

    // ==================== Commands ====================

    [RelayCommand(CanExecute = nameof(IsLoaded))]
    private void Manage()
    {
        var dialog = new Views.EnvironmentsWindow(this) { Owner = Application.Current.MainWindow };
        dialog.ShowDialog();
    }
}
