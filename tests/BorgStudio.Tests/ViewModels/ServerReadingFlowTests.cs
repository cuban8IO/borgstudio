using BorgStudio.App.Resources;
using BorgStudio.App.ViewModels;
using BorgStudio.Core.Repositories;
using BorgStudio.Providers.Server;
using BorgStudio.Tests.TestSupport;

namespace BorgStudio.Tests.ViewModels;

/// <summary>
/// A repository the BorgStudio Server reads (fake interface): the archive list and the contents come from the server,
/// restoring writes the server's tar here (or borg restores, if chosen), mounting signs in to the server's SMB share.
/// </summary>
public sealed class ServerReadingFlowTests : IDisposable
{
    private const string ArchiveName = "Documents-host-2026-11-06T10:00:00";
    private const string ArchiveId = "a1b2c3d4";

    private readonly TestServices _test = new();

    public ServerReadingFlowTests()
    {
        _test.Vault.SetUp("123456");
        _test.Smb.Root = _test.Directory.Combine("shares");
        ServerProvider.ContentsPollInterval = TimeSpan.Zero;
        _test.Borg.Archives.Add((ArchiveName, new DateTime(2026, 11, 6, 10, 0, 0)));
    }

    public void Dispose() => _test.Dispose();

    private FakeBorgStudioServer Server => _test.ServerApi;

    private FakeDialogs Dialogs => _test.Dialogs;

    private string Target => _test.Directory.Combine("restore");

    /// <summary>A repository on the server, connected here; the server got the passphrase and read one archive.</summary>
    private async Task<RepositoryConfig> ConnectAsync()
    {
        var laptop = Server.AddRepository("laptop");
        var editor = new RepositoryEditorViewModel(_test.Services, FakeBorg.Installation);
        editor.SelectedProvider = editor.Providers.Single(option => option.Provider.Id == ServerProvider.ProviderId);
        editor.NextCommand.Execute(null);
        var picker = editor.Server!;
        Dialogs.TextAnswers.Enqueue("backup.test:8443");
        await picker.PairCommand.ExecuteAsync(null);
        await picker.LoadAsync();
        picker.SelectedRepository = picker.Repositories.Single(option => option.Repository!.Id == laptop.Id);
        editor.Passphrase = "secret";
        editor.StorageAsk = true;
        _test.Borg.EncryptionMode = "repokey-blake2";
        Dialogs.ConfirmAnswers.Enqueue(true);
        await editor.ConfirmCommand.ExecuteAsync(null);
        Assert.Empty(editor.Errors);
        var saved = editor.Result!.Repository;
        Assert.True(saved.MaintainedByServer);
        _test.Store.Save([.. _test.Store.Load().Repositories, saved]);

        Server.Archives[laptop.Id] =
        [
            new ServerArchive(ArchiveId, ArchiveName, new DateTimeOffset(2026, 11, 6, 10, 0, 0, TimeSpan.Zero), "host", "me", "before the trip",
                90, 51_200, 40_000, 1_000, 2),
        ];
        _test.Borg.Calls.Clear();
        return saved;
    }

    /// <summary>The main window with the repository's archives listed (by the server, unless it cannot be reached).</summary>
    private async Task<MainViewModel> ShowArchivesAsync(RepositoryConfig repository, bool withBorg = true)
    {
        var main = new MainViewModel(_test.Services);
        if (withBorg)
        {
            await main.CheckBorgCommand.ExecuteAsync(null);
            _test.Borg.Calls.Clear();
        }
        main.SelectedRepository = main.Repositories.Single(item => item.Config.Id == repository.Id);
        main.SelectedDetailsTab = MainViewModel.ArchivesTab;
        await main.ArchivesLoad;
        return main;
    }

    private static async Task StartAsync(RestoreViewModel restore)
    {
        await restore.StartCommand.ExecuteAsync(null);
        await restore.Running;
    }

    [Fact]
    public async Task The_server_lists_the_archives_with_their_details_without_borg()
    {
        var repository = await ConnectAsync();
        var main = await ShowArchivesAsync(repository, withBorg: false);

        var archive = Assert.Single(main.Archives);
        Assert.Equal((ArchiveName, "before the trip"), (archive.Name, archive.Comment));
        Assert.True(archive.HasDetails);
        Assert.Equal(BorgTexts.Size(1_000), archive.NewText);
        Assert.Equal(BorgTexts.Duration(TimeSpan.FromSeconds(90)), archive.DurationText);
        Assert.Null(main.ArchivesError);
        Assert.Empty(_test.Borg.Calls);
        Assert.False(main.LoadMoreArchiveDetailsCommand.CanExecute(null));

        main.SelectedArchive = archive;
        Assert.True(main.OpenArchiveCommand.CanExecute(null));
        Assert.True(main.SearchArchivesCommand.CanExecute(null));
        Assert.True(main.MountArchiveCommand.CanExecute(null));
        // Kept for the next start; the server knows the list, so nothing is reported.
        Assert.Equal(ArchiveName, Assert.Single(_test.Archives.Load(repository.Id)!).Name);
        Assert.DoesNotContain(Server.Reports, report => report["kind"]?.GetValue<string>() == "archives");
    }

    [Fact]
    public async Task Browsing_waits_while_the_server_reads_and_restoring_writes_what_it_sends()
    {
        var repository = await ConnectAsync();
        var main = await ShowArchivesAsync(repository);
        main.SelectedArchive = main.Archives.Single();
        Server.ContentsPendingPolls = 2;
        RestoreViewModel? seen = null;
        Dialogs.Browser = async browser =>
        {
            await main.BrowserLoad;
            browser.Entries.Single(entry => entry.Name == "Invoices").IsSelected = true;
            browser.Entries.Single(entry => entry.Name == "letter.txt").IsSelected = true;
            Dialogs.Restore = async restore =>
            {
                seen = restore;
                Assert.True(restore.CanChooseWay);
                Assert.True(restore.ThroughServer);
                restore.TargetFolder = Target;
                await StartAsync(restore);
            };
            await browser.RestoreSelectionCommand.ExecuteAsync(null);
        };
        await main.OpenArchiveCommand.ExecuteAsync(null);

        Assert.True(seen!.IsDone);
        Assert.Equal("from server", File.ReadAllText(Path.Combine(Target, "letter.txt")));
        Assert.Equal("from server", File.ReadAllText(Path.Combine(Target, "Invoices", "invoice-2026.pdf")));
        Assert.Equal(["home/me/Documents/Invoices", "home/me/Documents/letter.txt"], Assert.Single(Server.TarRequests).Order(StringComparer.Ordinal));
        Assert.Equal(0, Server.ContentsPendingPolls);
        Assert.Empty(_test.Borg.Calls);
        // The contents are cached: browsing again does not ask the server.
        Assert.True(_test.Archives.HasContents(repository.Id, ArchiveId));
    }

    [Fact]
    public async Task Restoring_with_borg_instead_asks_for_the_passphrase_then()
    {
        var repository = await ConnectAsync();
        var main = await ShowArchivesAsync(repository);
        main.SelectedArchive = main.Archives.Single();
        Dialogs.Browser = async browser =>
        {
            await main.BrowserLoad;
            browser.Entries.Single(entry => entry.Name == "letter.txt").IsSelected = true;
            Dialogs.Restore = async restore =>
            {
                restore.UseBorg = true;
                restore.TargetFolder = Target;
                Dialogs.Passphrases.Enqueue("secret");
                await StartAsync(restore);
                Assert.True(restore.IsDone);
            };
            await browser.RestoreSelectionCommand.ExecuteAsync(null);
        };
        await main.OpenArchiveCommand.ExecuteAsync(null);

        Assert.Contains("extract", _test.Borg.Commands);
        Assert.Empty(Server.TarRequests);
        Assert.Equal("restored", File.ReadAllText(Path.Combine(Target, "letter.txt")));
    }

    [Fact]
    public async Task An_unreachable_server_leaves_listing_to_borg()
    {
        var repository = await ConnectAsync();
        Server.Unreachable = true;
        Dialogs.Passphrases.Enqueue("secret");
        var main = await ShowArchivesAsync(repository);

        Assert.Contains("list", _test.Borg.Commands);
        Assert.Equal(ArchiveName, Assert.Single(main.Archives).Name);
    }

    [Fact]
    public async Task Mounting_through_the_server_sets_the_share_password_once_and_signs_in()
    {
        var repository = await ConnectAsync();
        var main = await ShowArchivesAsync(repository, withBorg: false);
        main.SelectedArchive = main.Archives.Single();

        // No password on the server yet: chosen here (too short first), kept in the vault.
        Dialogs.Secrets.Enqueue("short");
        Dialogs.Secrets.Enqueue("share-password");
        await main.MountArchiveCommand.ExecuteAsync(null);
        await main.MountTask;

        Assert.Null(main.ArchivesError);
        Assert.Empty(Dialogs.Choices); // borg is not here: nothing to choose
        Assert.Equal("share-password", Server.SmbPassword);
        Assert.Contains("8 characters", Dialogs.SecretErrors[1]);
        Assert.Equal("share-password", _test.Vault.GetSecret("borgstudio-server-smb/backup.test/alice"));
        var onServer = Assert.Single(Server.Mounts);
        Assert.Equal(ArchiveId, onServer.ArchiveId);
        Assert.Equal((@"\\backup.test\bs-1", "alice"), Assert.Single(_test.Smb.Connects));
        var mount = Assert.Single(main.Mounts);
        Assert.True(mount.ThroughServer);
        Assert.Equal(Path.Combine(_test.Smb.Root, onServer.Id.ToString()), Assert.Single(Dialogs.OpenedFolders));

        // Mounted already: just opened again.
        await main.MountArchiveCommand.ExecuteAsync(null);
        await main.MountTask;
        Assert.Single(Server.Mounts);
        Assert.Equal(2, Dialogs.OpenedFolders.Count);

        await mount.UnmountCommand.ExecuteAsync(null);
        Assert.Empty(main.Mounts);
        Assert.Equal(onServer.Id, Assert.Single(Server.Unmounted));
        Assert.Single(_test.Smb.Disconnects);

        // The password changed elsewhere: asked again, and the new one is kept.
        _test.Smb.Password = "changed-password";
        Dialogs.Secrets.Enqueue("changed-password");
        await main.MountArchiveCommand.ExecuteAsync(null);
        await main.MountTask;
        Assert.Single(main.Mounts);
        Assert.Equal("changed-password", _test.Vault.GetSecret("borgstudio-server-smb/backup.test/alice"));
        Assert.NotNull(Dialogs.SecretErrors[^1]);
    }

    [Fact]
    public async Task With_borg_here_mounting_asks_which_way()
    {
        var repository = await ConnectAsync();
        var main = await ShowArchivesAsync(repository);
        main.SelectedArchive = main.Archives.Single();

        // Cancelled: nothing happens.
        await main.MountArchiveCommand.ExecuteAsync(null);
        await main.MountTask;
        Assert.Contains(Strings.MountWayTitle, Dialogs.Shown);
        Assert.Empty(Server.Mounts);
        Assert.Empty(main.Mounts);

        Server.SmbAvailable = false;
        Dialogs.Choices.Enqueue(true);
        await main.MountArchiveCommand.ExecuteAsync(null);
        await main.MountTask;
        Assert.Equal(BorgTexts.Format(Strings.MountFailed, Strings.MountServerNoShares), main.ArchivesError);
        Assert.Empty(Server.Mounts);
    }
}
