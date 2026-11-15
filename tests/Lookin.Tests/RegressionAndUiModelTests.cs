using System.Globalization;
using System.Reflection;
using System.Windows;
using Lookin.App.Converters;
using Lookin.App.Services;
using Lookin.App.ViewModels;
using Lookin.Core.Models;
using Lookin.Core.Safety;
using Lookin.Monitor.Contracts;
using Lookin.Monitor.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Lookin.Tests;

public class RegressionAndUiModelTests
{
    #region 1. PathSafetyGuard Drive Letters Without Slash Regression

    [Theory]
    [InlineData("C:")]
    [InlineData("c:")]
    [InlineData("D:")]
    [InlineData("d:")]
    [InlineData("e:")]
    [InlineData("Z:")]
    public void PathSafetyGuard_DriveRootWithoutSlash_BlocksAllLettersCaseInsensitive(string driveLetter)
    {
        var guard = new PathSafetyGuard();

        var eval = guard.EvaluatePath(driveLetter);

        Assert.Equal(PathSafetyLevel.BlockedSystemCritical, eval.Level);
        Assert.False(guard.IsDeletionAllowed(driveLetter));
        Assert.Contains("raiz", eval.Reason, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region 2. FlexibleVisibilityConverter Matrix Tests

    [Theory]
    [InlineData(true, null, Visibility.Visible)]
    [InlineData(false, null, Visibility.Collapsed)]
    [InlineData(true, "Inverse", Visibility.Collapsed)]
    [InlineData(false, "Inverse", Visibility.Visible)]
    [InlineData(true, "inverse", Visibility.Collapsed)]
    [InlineData(false, "inverse", Visibility.Visible)]
    public void FlexibleVisibilityConverter_WithBoolean_ConvertsCorrectly(bool value, string? parameter, Visibility expected)
    {
        var converter = new FlexibleVisibilityConverter();
        var result = converter.Convert(value, typeof(Visibility), parameter, CultureInfo.InvariantCulture);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(0, null, Visibility.Collapsed)]
    [InlineData(1, null, Visibility.Visible)]
    [InlineData(42, null, Visibility.Visible)]
    [InlineData(-5, null, Visibility.Collapsed)]
    [InlineData(0, "Inverse", Visibility.Visible)]
    [InlineData(10, "Inverse", Visibility.Collapsed)]
    [InlineData(-2, "Inverse", Visibility.Visible)]
    public void FlexibleVisibilityConverter_WithInteger_ConvertsCorrectly(int value, string? parameter, Visibility expected)
    {
        var converter = new FlexibleVisibilityConverter();
        var result = converter.Convert(value, typeof(Visibility), parameter, CultureInfo.InvariantCulture);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(0L, null, Visibility.Collapsed)]
    [InlineData(1024L, null, Visibility.Visible)]
    [InlineData(-10L, null, Visibility.Collapsed)]
    [InlineData(0L, "Inverse", Visibility.Visible)]
    [InlineData(1024L, "Inverse", Visibility.Collapsed)]
    public void FlexibleVisibilityConverter_WithLong_ConvertsCorrectly(long value, string? parameter, Visibility expected)
    {
        var converter = new FlexibleVisibilityConverter();
        var result = converter.Convert(value, typeof(Visibility), parameter, CultureInfo.InvariantCulture);
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData(null, null, Visibility.Collapsed)]
    [InlineData("", null, Visibility.Collapsed)]
    [InlineData("   ", null, Visibility.Collapsed)]
    [InlineData("Texto visível", null, Visibility.Visible)]
    [InlineData(null, "Inverse", Visibility.Visible)]
    [InlineData("", "Inverse", Visibility.Visible)]
    [InlineData("   ", "Inverse", Visibility.Visible)]
    [InlineData("Texto visível", "Inverse", Visibility.Collapsed)]
    public void FlexibleVisibilityConverter_WithStringAndNull_ConvertsCorrectly(string? value, string? parameter, Visibility expected)
    {
        var converter = new FlexibleVisibilityConverter();
        var result = converter.Convert(value, typeof(Visibility), parameter, CultureInfo.InvariantCulture);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void FlexibleVisibilityConverter_WithCollections_ConvertsCorrectly()
    {
        var converter = new FlexibleVisibilityConverter();

        // Empty list
        var emptyList = new List<string>();
        Assert.Equal(Visibility.Collapsed, converter.Convert(emptyList, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Visible, converter.Convert(emptyList, typeof(Visibility), "Inverse", CultureInfo.InvariantCulture));

        // Populated list
        var populatedList = new List<string> { "Item 1", "Item 2" };
        Assert.Equal(Visibility.Visible, converter.Convert(populatedList, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(populatedList, typeof(Visibility), "Inverse", CultureInfo.InvariantCulture));

        // Custom IEnumerable (non-ICollection)
        static IEnumerable<int> YieldEmpty()
        {
            yield break;
        }

        static IEnumerable<int> YieldItems()
        {
            yield return 1;
            yield return 2;
        }

        Assert.Equal(Visibility.Collapsed, converter.Convert(YieldEmpty(), typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Visible, converter.Convert(YieldItems(), typeof(Visibility), null, CultureInfo.InvariantCulture));
    }

    #endregion

    #region 3. SettingsViewModel & Thresholds Preservation Tests

    [Fact]
    public async Task SettingsViewModel_SaveSettingsAsync_PreservesThresholdsAndAutoScanSettings()
    {
        string tempDbPath = Path.Combine(Path.GetTempPath(), $"lookin_test_settings_{Guid.NewGuid():N}.db");
        using var db = new LookinDatabase(tempDbPath);
        await db.InitializeAsync();

        // Configure custom Thresholds and AutoFullScanIntervalHours in database
        var customThresholds = new DriveThresholdSettings(
            WarningFreePercent: 18.5,
            CriticalFreePercent: 6.5,
            WarningFreeBytes: 30L * 1024 * 1024 * 1024,
            CriticalFreeBytes: 8L * 1024 * 1024 * 1024,
            RapidGrowthThresholdBytes: 15L * 1024 * 1024 * 1024);

        var initialSettings = new MonitorSettings(
            StartWithWindows: false,
            MinimizeToTrayOnClose: true,
            EnableToastNotifications: true,
            DiskCheckIntervalMinutes: 10,
            FolderWatchIntervalMinutes: 45,
            Thresholds: customThresholds,
            DefaultDeleteToRecycleBin: true,
            AutoFullScanIntervalHours: 72);

        await db.SaveSettingsAsync(initialSettings);

        // Inject temp db into AppServices.Database via reflection
        var dbProperty = typeof(AppServices).GetProperty("Database", BindingFlags.Static | BindingFlags.Public);
        var originalDb = dbProperty?.GetValue(null);

        try
        {
            dbProperty?.SetValue(null, db);

            // Instantiate SettingsViewModel without STA requirement
            var vm = new SettingsViewModel
            {
                DiskCheckIntervalMinutes = 20,
                FolderWatchIntervalMinutes = 60,
                EnableToastNotifications = false,
                DefaultDeleteToRecycleBin = false
            };

            await vm.SaveSettingsAsync();

            Assert.Equal("Configurações salvas com sucesso!", vm.StatusMessage);

            // Fetch persisted settings from database
            var persisted = await db.GetSettingsAsync();

            // Verify modified UI fields
            Assert.Equal(20, persisted.DiskCheckIntervalMinutes);
            Assert.Equal(60, persisted.FolderWatchIntervalMinutes);
            Assert.False(persisted.EnableToastNotifications);
            Assert.False(persisted.DefaultDeleteToRecycleBin);

            // VERIFY STRICT PRESERVATION OF NON-UI SETTINGS
            Assert.Equal(72, persisted.AutoFullScanIntervalHours);
            Assert.NotNull(persisted.Thresholds);
            Assert.Equal(18.5, persisted.Thresholds.WarningFreePercent);
            Assert.Equal(6.5, persisted.Thresholds.CriticalFreePercent);
            Assert.Equal(30L * 1024 * 1024 * 1024, persisted.Thresholds.WarningFreeBytes);
            Assert.Equal(8L * 1024 * 1024 * 1024, persisted.Thresholds.CriticalFreeBytes);
            Assert.Equal(15L * 1024 * 1024 * 1024, persisted.Thresholds.RapidGrowthThresholdBytes);
        }
        finally
        {
            // Restore original AppServices.Database
            dbProperty?.SetValue(null, originalDb);

            db.Dispose();
            SqliteConnection.ClearAllPools();
            TryDeleteFile(tempDbPath);
            TryDeleteFile(tempDbPath + "-wal");
            TryDeleteFile(tempDbPath + "-shm");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    #endregion
}
