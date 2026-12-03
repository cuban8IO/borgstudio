using System.Text.Json.Nodes;
using BorgStudio.App.Services;
using BorgStudio.App.ViewModels;
using BorgStudio.Core.Backups;
using BorgStudio.Core.Notifications;
using BorgStudio.Core.Repositories;
using BorgStudio.Core.Settings;
using BorgStudio.Core.Storage;
using BorgStudio.Providers.Server;
using BorgStudio.Tests.TestSupport;

namespace BorgStudio.Tests.ViewModels;

/// <summary>
/// Repositories on a BorgStudio Server: the server tells about their problems by e-mail and webhook itself, so BorgStudio
/// sends only what the server cannot know, and its daily summary covers only the other repositories.
/// </summary>
public sealed class ServerNotificationFlowTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 12, 3);

    private readonly TestServices _test = new();
    private readonly RepositoryConfig _server;
    private readonly RepositoryConfig _disk;

    public ServerNotificationFlowTests()
    {
        _server = new RepositoryConfig
        {
            Id = Guid.NewGuid(),
            Name = "Office server",
            ProviderId = ServerProvider.ProviderId,
            ProviderValues = new Dictionary<string, string>
            {
                [ServerProvider.ServerKey] = FakeBorgStudioServer.Url,
                [ServerProvider.RepositoryIdKey] = Guid.NewGuid().ToString(),
            },
            EncryptionMode = "repokey-blake2",
        };
        _disk = new RepositoryConfig
        {
            Id = Guid.NewGuid(),
            Name = "Disk",
            ProviderId = "local",
            ProviderValues = new Dictionary<string, string> { ["path"] = _test.Directory.Combine("repo") },
            PassphraseMode = PassphraseMode.None,
            EncryptionMode = "none",
        };
        _test.Store.Save([_server, _disk]);
        _test.Settings.Save(new AppSettings
        {
            Notifications = new NotificationSettings
            {
                Webhook = new WebhookChannel
                {
                    Enabled = true,
                    Url = "https://example.com/hook",
                    DailySummary = true,
                    Events = [.. Enum.GetValues<NotificationEvent>().Where(e => e != NotificationEvent.Summary)],
                },
                SummaryWhenAllWell = true,
            },
        });
    }

    public void Dispose() => _test.Dispose();

    private List<JsonNode> Posted => [.. _test.Http.Requests.Select(request => JsonNode.Parse(request.Body)!)];

    private static BackupRunSummary Run(DateTime started, BackupOutcome outcome) => new()
    {
        Started = new DateTimeOffset(started),
        Duration = TimeSpan.FromMinutes(2),
        Outcome = outcome,
        Message = outcome == BackupOutcome.Failed ? "disk gone" : null,
    };

    [Fact]
    public async Task Only_successful_backups_of_server_repositories_go_by_webhook()
    {
        var notifications = new RunNotifications(_test.Services);
        var job = new BackupJob { Id = Guid.NewGuid(), Name = "Laptop", RepositoryId = _server.Id };
        var local = new BackupJob { Id = Guid.NewGuid(), Name = "Documents", RepositoryId = _disk.Id };
        _test.Jobs.Save([job, local]);

        await notifications.NotifyAsync(job, Run(Today.AddHours(1), BackupOutcome.Succeeded), _test.Vault);
        await notifications.NotifyAsync(job, Run(Today.AddHours(2), BackupOutcome.Failed), _test.Vault);
        await notifications.NotifyAsync(job, Run(Today.AddHours(2.5), BackupOutcome.Succeeded), _test.Vault);
        await notifications.NotifyStorageAsync(_server,
            new StorageUsage { Measured = DateTimeOffset.Now, Source = StorageSource.Disk, Total = 100, Free = 1 }, _test.Vault);
        await notifications.NotifyAsync(local, Run(Today.AddHours(3), BackupOutcome.Failed), _test.Vault);

        // The failure, the recovery and the storage of the server's repository: the server tells about them.
        Assert.Equal([("succeeded", "Laptop"), ("failed", "Documents")], Posted.Select(body => ((string?)body["event"], (string?)body["job"])));
    }

    [Fact]
    public async Task The_daily_check_leaves_server_repositories_to_the_server()
    {
        var server = new BackupJob { Id = Guid.NewGuid(), Name = "Laptop", RepositoryId = _server.Id, OverdueDays = 2 };
        var local = new BackupJob { Id = Guid.NewGuid(), Name = "Documents", RepositoryId = _disk.Id };
        _test.Jobs.Save([server, local]);
        var history = new BackupRunHistory(_test.Directory.Combine("history"));
        history.Add(server.Id, Run(Today.AddDays(-5), BackupOutcome.Succeeded));
        history.Add(server.Id, Run(Today.AddHours(2), BackupOutcome.Failed));
        history.Add(local.Id, Run(Today.AddHours(3), BackupOutcome.Succeeded));
        DailyCheckState.ForDataDirectory(_test.Directory.Path).Record(Today.AddDays(-1).AddHours(8));

        await new DailyCheck(_test.Services).RunAsync(Today.AddHours(8), _test.Vault);

        var summary = Assert.Single(Posted);
        Assert.Equal("summary", (string?)summary["event"]);
        var text = (string)summary["message"]!;
        Assert.Contains("Documents", text);
        Assert.DoesNotContain("Laptop", text);

        // Only server repositories: no summary at all.
        _test.Http.Requests.Clear();
        _test.Store.Save([_server]);
        await new DailyCheck(_test.Services).RunAsync(Today.AddDays(1).AddHours(8), _test.Vault);
        Assert.Empty(Posted);
    }

    [Fact]
    public void The_settings_and_the_job_editor_point_to_the_servers_page()
    {
        var main = new MainViewModel(_test.Services);
        var link = Assert.Single(new NotificationsViewModel(main).ServerLinks);
        Assert.Equal(FakeBorgStudioServer.Url + "notifications", link.Url);
        link.OpenCommand.Execute(null);
        Assert.Equal(FakeBorgStudioServer.Url + "notifications", _test.Dialogs.OpenedUrls[^1]);

        Assert.True(new BackupJobEditorViewModel(_server, FakeBorg.Installation, _test.Dialogs).ServerNotifies);
        Assert.False(new BackupJobEditorViewModel(_disk, FakeBorg.Installation, _test.Dialogs).ServerNotifies);
    }
}
