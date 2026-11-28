using System.IO;
using System.Windows;
using System.Windows.Interop;
using PayloadPanda.Helpers;
using PayloadPanda.Services;
using PayloadPanda.ViewModels;

namespace PayloadPanda;

public partial class App : Application
{
    public static HttpService HttpService { get; } = new();
    public static RawSocketService RawSocketService { get; } = new();
    public static PersistenceService PersistenceService { get; } = new();
    public static AiImportService AiImportService { get; } = new();
    public static SavedRequestService SavedRequestService { get; } = new();
    public static RequestTabSessionService RequestTabSessionService { get; } = new();
    public static CollectionService CollectionService { get; } = new();
    public static EnvironmentService EnvironmentService { get; } = new();
    public static MainViewModel MainViewModel { get; } = new(HttpService, RawSocketService, PersistenceService, AiImportService, SavedRequestService, RequestTabSessionService, CollectionService, EnvironmentService);

    private SingleInstance? _singleInstance;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // One instance per data folder: a second one would overwrite the first's tabs.json.
        _singleInstance = new SingleInstance(Path.GetFullPath(AppPaths.DataFolder));
        if (!_singleInstance.IsFirst)
        {
            _singleInstance.SignalFirst();
            Shutdown();
            return;
        }
        _singleInstance.OnActivateRequested(() => Dispatcher.BeginInvoke(() =>
        {
            if (MainWindow is { } window)
                SingleInstance.BringToFront(new WindowInteropHelper(window).Handle);
        }));

        StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
        base.OnStartup(e);

        // Last-resort handlers: surface the error instead of tearing the app down,
        // and keep a record in errors.log.
        DispatcherUnhandledException += (_, args) =>
        {
            ErrorLog.Write("Unhandled UI exception", args.Exception);
            MessageBox.Show($"Unexpected error: {args.Exception.Message}",
                "PayloadPanda", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            ErrorLog.Write("Unobserved task exception", args.Exception);
            args.SetObserved();
        };

        // Each load is isolated so, e.g., a bad history file doesn't also hide the saved requests.
        // Tabs are restored right after settings so the window shows the real session at once;
        // the saved-request library (potentially thousands of files) loads after that.
        var failures = new List<string>();
        await TryLoadAsync("settings", MainViewModel.LoadSettingsFromDiskAsync, failures);
        await TryLoadAsync("tab session (tab autosave is paused for this run)", MainViewModel.RestoreTabsFromDiskAsync, failures);
        // Small and needed by any send, so before the history and the libraries.
        await TryLoadAsync("environments", MainViewModel.Environments.LoadFromDiskAsync, failures);
        await TryLoadAsync("history", MainViewModel.LoadHistoryFromDiskAsync, failures);
        if (await TryLoadAsync("saved requests", MainViewModel.LoadSavedRequestsFromDiskAsync, failures))
            MainViewModel.RelinkTabsToSavedRequests(); // only against a complete library
        if (await TryLoadAsync("collections", MainViewModel.Collections.LoadFromDiskAsync, failures))
            MainViewModel.RelinkTabsToCollections();
        if (failures.Count > 0)
        {
            MessageBox.Show($"Failed to load saved data:\n\n{string.Join("\n", failures)}",
                "PayloadPanda", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static async Task<bool> TryLoadAsync(string what, Func<Task> load, List<string> failures)
    {
        try
        {
            await load();
            return true;
        }
        catch (Exception ex)
        {
            ErrorLog.Write($"Load {what}", ex);
            failures.Add($"{what}: {ex.Message}");
            return false;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // An instance that handed over to an already running one has no session to save.
        if (_singleInstance is { IsFirst: true })
            MainViewModel.SaveTabsSessionNowAsync().GetAwaiter().GetResult();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
