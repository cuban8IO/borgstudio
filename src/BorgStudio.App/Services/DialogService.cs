using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using BorgStudio.App.Resources;
using BorgStudio.App.ViewModels;
using BorgStudio.App.Views;

namespace BorgStudio.App.Services;

/// <summary>
/// Dialogs shown modally over <paramref name="owner"/>. The windows of longer work (archive browser, search, versions,
/// comparison, export, update) opened from the main window leave it usable: they stay in front of it, and the status
/// bar's list of running tasks can bring them back or stop their work.
/// </summary>
public sealed class DialogService(Window owner) : IDialogService
{
    /// <summary>Over the main window: shown beside it (it stays usable); over any other window: modally, as dialogs are.</summary>
    private Task ShowWorkWindowAsync(Window window)
    {
        if (owner is not MainWindow)
            return window.ShowDialog(owner);
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        window.Show(owner);
        return closed.Task;
    }

    public void BringToFront(object viewModel)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop
            || desktop.Windows.FirstOrDefault(window => ReferenceEquals(window.DataContext, viewModel)) is not { } found)
            return;
        if (found.WindowState == WindowState.Minimized)
            found.WindowState = WindowState.Normal;
        found.Activate();
    }

    public Task<bool> ConfirmAsync(string title, string message, string confirmText, string? cancelText = null) =>
        new MessageWindow(title, message, confirmText, cancelText ?? Strings.Cancel).ShowDialog<bool>(owner);

    public Task<bool?> ChooseAsync(string title, string message, string firstText, string secondText) =>
        new MessageWindow(title, message, firstText, Strings.Cancel, secondText).ShowDialog<bool?>(owner);

    public Task ShowMessageAsync(string title, string message, string? buttonText = null) =>
        new MessageWindow(title, message, buttonText ?? Strings.Ok, cancelText: null).ShowDialog<bool>(owner);

    public Task<string?> AskPassphraseAsync(string repositoryName) =>
        new PassphraseWindow(repositoryName).ShowDialog<string?>(owner);

    public Task<string?> AskPinAsync(string? error = null) =>
        new PinWindow(PinWindow.Mode.Unlock, error).ShowDialog<string?>(owner);

    public Task<string?> AskNewPinAsync() =>
        new PinWindow(PinWindow.Mode.Create).ShowDialog<string?>(owner);

    public Task<string?> AskSecretAsync(string title, string prompt, string? error = null) =>
        new PassphraseWindow(title, prompt, error).ShowDialog<string?>(owner);

    public Task<string?> AskTextAsync(string title, string prompt, string initial) =>
        new TextInputWindow(title, prompt, initial).ShowDialog<string?>(owner);

    public async Task<string?> PickSaveFileAsync(string title, string suggestedFileName, string? defaultExtension = "txt")
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PickFolderAsync(string title)
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public async Task<string?> PickOpenFileAsync(string title)
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public async Task CopyToClipboardAsync(string text)
    {
        if (owner.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(text);
    }

    public async Task OpenFolderAsync(string path)
    {
        if (await owner.Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path)))
            return;
        // Explorer also opens \\wsl.localhost\… folders the launcher may refuse.
        if (OperatingSystem.IsWindows())
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true })?.Dispose();
    }

    public void RestartApp(System.Diagnostics.ProcessStartInfo? instead = null)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime
            { MainWindow: MainWindow main })
            main.Restart(instead);
    }

    public Task ShowUpdateAsync(UpdateViewModel update) =>
        ShowWorkWindowAsync(new UpdateWindow { DataContext = update });

    public Task ShowRepositoryEditorAsync(RepositoryEditorViewModel editor) =>
        new RepositoryEditorWindow { DataContext = editor }.ShowDialog(owner);

    public Task ShowBackupJobEditorAsync(BackupJobEditorViewModel editor) =>
        new BackupJobEditorWindow { DataContext = editor }.ShowDialog(owner);

    public Task<bool> ConfirmPruneAsync(PrunePreviewViewModel preview) =>
        new PrunePreviewWindow { DataContext = preview }.ShowDialog<bool>(owner);

    public Task ShowArchiveBrowserAsync(ArchiveBrowserViewModel browser) =>
        ShowWorkWindowAsync(new ArchiveBrowserWindow { DataContext = browser });

    public Task ShowRestoreAsync(RestoreViewModel restore) =>
        new RestoreWindow { DataContext = restore }.ShowDialog(owner);

    public Task ShowArchiveSearchAsync(ArchiveSearchViewModel search) =>
        ShowWorkWindowAsync(new ArchiveSearchWindow { DataContext = search });

    public Task ShowFileVersionsAsync(FileVersionsViewModel versions) =>
        ShowWorkWindowAsync(new FileVersionsWindow { DataContext = versions });

    public async Task<string?> PickArchiveExportFileAsync(string title, string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = "zip",
            ShowOverwritePrompt = true,
            FileTypeChoices =
            [
                new FilePickerFileType("zip") { Patterns = ["*.zip"] },
                new FilePickerFileType("tar.gz") { Patterns = ["*.tar.gz"] },
                new FilePickerFileType("tar.zst") { Patterns = ["*.tar.zst"] },
                new FilePickerFileType("tar") { Patterns = ["*.tar"] },
            ],
        });
        return file?.TryGetLocalPath();
    }

    public async Task OpenUrlAsync(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
            await owner.Launcher.LaunchUriAsync(uri);
    }

    public Task ShowServerPairingAsync(ServerPairingViewModel pairing)
    {
        pairing.Dialogs = this;
        return new ServerPairingWindow { DataContext = pairing }.ShowDialog(owner);
    }

    public Task<bool> ShowPublicKeyAsync(string title, string instructions, string publicKey) =>
        new PublicKeyWindow(title, instructions, publicKey).ShowDialog<bool>(owner);

    public async Task<bool> AskOnTopAsync(string title, string message, string confirmText, string cancelText,
        CancellationToken cancellationToken)
    {
        var window = new MessageWindow(title, message, confirmText, cancelText)
        {
            Topmost = true,
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        var closed = new TaskCompletionSource();
        window.Closed += (_, _) => closed.TrySetResult();
        await using var away = cancellationToken.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(window.Close));
        window.Show();
        window.Activate();
        await closed.Task;
        return window.Confirmed;
    }

    public Task ShowArchiveExportAsync(ArchiveExportViewModel export) =>
        ShowWorkWindowAsync(new ArchiveExportWindow { DataContext = export });

    public Task<bool> PickArchivesToCompareAsync(ArchiveComparePickerViewModel picker) =>
        new ArchiveCompareWindow { DataContext = picker }.ShowDialog<bool>(owner);

    public Task ShowArchiveDiffAsync(ArchiveDiffViewModel diff) =>
        ShowWorkWindowAsync(new ArchiveDiffWindow { DataContext = diff });
}
