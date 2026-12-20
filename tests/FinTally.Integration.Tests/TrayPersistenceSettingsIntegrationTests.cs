using FinTally.Application.Models;
using FinTally.Infrastructure.Persistence;
using FinTally.Infrastructure.Persistence.Repositories;
using Microsoft.Data.Sqlite;

namespace FinTally.Integration.Tests;

public sealed class TrayPersistenceSettingsIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteDatabaseInitializer _initializer;

    public TrayPersistenceSettingsIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "FinTallyTrayTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var options = new DatabaseOptions
        {
            DatabasePath = Path.Combine(_tempDir, "fintally_tray_test.db"),
            BackupDirectory = Path.Combine(_tempDir, "backups"),
            MaxBackupRetentionCount = 3
        };

        _connectionFactory = new SqliteConnectionFactory(options);
        _initializer = new SqliteDatabaseInitializer(_connectionFactory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
                // 忽略临时目录清理占用
            }
        }
    }

    [Fact]
    public async Task FreshDatabase_SeedsDefaultTrayPersistenceSettings_AndPersistsUpdates()
    {
        await _initializer.InitializeAsync();

        var settingsRepo = new SettingsRepository(_connectionFactory);
        IReadOnlyDictionary<string, string> initialSettings = await settingsRepo.GetAllAsync();

        Assert.Equal("true", initialSettings[AppSettingKeys.MinimizeToTrayOnClose]);
        Assert.Equal("false", initialSettings[AppSettingKeys.MinimizeToTrayOnMinimize]);

        var trayOptions = new TrayPersistenceOptions();
        trayOptions.LoadFromSettings(initialSettings);
        Assert.True(trayOptions.MinimizeToTrayOnClose);
        Assert.False(trayOptions.MinimizeToTrayOnMinimize);

        await settingsRepo.SetAsync(AppSettingKeys.MinimizeToTrayOnClose, "false");
        await settingsRepo.SetAsync(AppSettingKeys.MinimizeToTrayOnMinimize, "true");

        IReadOnlyDictionary<string, string> updatedSettings = await settingsRepo.GetAllAsync();
        trayOptions.LoadFromSettings(updatedSettings);
        Assert.False(trayOptions.MinimizeToTrayOnClose);
        Assert.True(trayOptions.MinimizeToTrayOnMinimize);
    }

    [Fact]
    public void LoadFromSettings_MissingKeys_DefaultsToCloseToTrayEnabled()
    {
        var trayOptions = new TrayPersistenceOptions
        {
            MinimizeToTrayOnClose = false,
            MinimizeToTrayOnMinimize = true
        };

        trayOptions.LoadFromSettings(new Dictionary<string, string>());

        Assert.True(trayOptions.MinimizeToTrayOnClose);
        Assert.False(trayOptions.MinimizeToTrayOnMinimize);
    }

    [Theory]
    [InlineData(new[] { "--tray" }, true)]
    [InlineData(new[] { "--TRAY" }, true)]
    [InlineData(new[] { "--minimized" }, true)]
    [InlineData(new[] { "/tray" }, true)]
    [InlineData(new[] { "/minimized" }, true)]
    [InlineData(new[] { "--other", "--tray" }, true)]
    [InlineData(new[] { "--other" }, false)]
    [InlineData(new string[0], false)]
    public void ShouldStartInTray_ParsesCommandLineFlags(string[] args, bool expected)
    {
        Assert.Equal(expected, TrayPersistenceOptions.ShouldStartInTray(args));
    }
}
