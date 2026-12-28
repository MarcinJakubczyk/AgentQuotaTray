using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using AgentQuotaTray.Models;
using AgentQuotaTray.Services;
using AgentQuotaTray.UI;

namespace AgentQuotaTray.Tests;

public sealed class MigrationTests : IDisposable
{
    private readonly string _rootTempDir;
    private readonly string _registryTestRoot;

    public MigrationTests()
    {
        _rootTempDir = Path.Combine(Path.GetTempPath(), "AgentQuotaTrayMigrationTests_" + Guid.NewGuid().ToString("N"));
        _registryTestRoot = $@"Software\AgentQuotaTrayTests\Run_{Guid.NewGuid():N}";
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootTempDir))
        {
            Directory.Delete(_rootTempDir, recursive: true);
        }

        Registry.CurrentUser.DeleteSubKeyTree(_registryTestRoot, throwOnMissingSubKey: false);
    }

    [Fact]
    public void MigrateFromLegacy_CopiesSettingsHistoryAndLinks_WhenTargetDoesNotExist()
    {
        var legacyDir = Path.Combine(_rootTempDir, "Legacy");
        var targetDir = Path.Combine(_rootTempDir, "Target");
        var legacyLinksDir = Path.Combine(legacyDir, "links");
        Directory.CreateDirectory(legacyLinksDir);

        File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"Language\":\"Polish\"}");
        File.WriteAllText(Path.Combine(legacyDir, "history.jsonl"), "{\"g5\":80}\n");
        File.WriteAllText(Path.Combine(legacyLinksDir, "link1.json"), "{\"Source\":\"s1\",\"Target\":\"t1\"}");

        var result = AppDataMigrator.MigrateFromLegacy(targetDir, legacyDir);

        Assert.True(result.HasMigratedFiles);
        Assert.Empty(result.Errors);
        Assert.Equal("{\"Language\":\"Polish\"}", File.ReadAllText(Path.Combine(targetDir, "settings.json")));
        Assert.Equal("{\"g5\":80}\n", File.ReadAllText(Path.Combine(targetDir, "history.jsonl")));
        Assert.Equal("{\"Source\":\"s1\",\"Target\":\"t1\"}", File.ReadAllText(Path.Combine(targetDir, "links", "link1.json")));
        Assert.True(File.Exists(Path.Combine(legacyDir, "settings.json")));
    }

    [Fact]
    public void MigrateFromLegacy_MigratesMissingFilesEvenWhenTargetFolderExists_WithoutOverwritingExisting()
    {
        var legacyDir = Path.Combine(_rootTempDir, "Legacy");
        var targetDir = Path.Combine(_rootTempDir, "Target");
        Directory.CreateDirectory(legacyDir);
        Directory.CreateDirectory(targetDir);

        File.WriteAllText(Path.Combine(targetDir, "app.log"), "existing log");
        File.WriteAllText(Path.Combine(targetDir, "settings.json"), "{\"Language\":\"English\"}");

        File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"Language\":\"Polish\"}");
        File.WriteAllText(Path.Combine(legacyDir, "history.jsonl"), "{\"g5\":50}\n");

        var result = AppDataMigrator.MigrateFromLegacy(targetDir, legacyDir);

        Assert.Empty(result.Errors);
        Assert.Equal(["history.jsonl"], result.MigratedFiles);
        Assert.Equal("{\"Language\":\"English\"}", File.ReadAllText(Path.Combine(targetDir, "settings.json")));
        Assert.Equal("{\"g5\":50}\n", File.ReadAllText(Path.Combine(targetDir, "history.jsonl")));
    }

    [Fact]
    public void MigrateFromLegacy_NoOpsWhenLegacyFolderDoesNotExist()
    {
        var legacyDir = Path.Combine(_rootTempDir, "MissingLegacy");
        var targetDir = Path.Combine(_rootTempDir, "Target");

        var result = AppDataMigrator.MigrateFromLegacy(targetDir, legacyDir);

        Assert.False(result.HasMigratedFiles);
        Assert.Empty(result.Errors);
        Assert.False(Directory.Exists(targetDir));
    }

    [Fact]
    public void AutostartManager_SetEnabledTrueAndFalse_UpdatesCurrentAndDeletesLegacyRegistryValues()
    {
        const string fakeExe = @"C:\Apps\AgentQuotaTray\AgentQuotaTray.exe";
        using (var key = Registry.CurrentUser.CreateSubKey(_registryTestRoot, writable: true))
        {
            Assert.NotNull(key);
            key.SetValue(AutostartManager.LegacyValueName, @"C:\Old\AntigravityQuotaTray.exe", RegistryValueKind.String);
        }

        var manager = new AutostartManager(_registryTestRoot, fakeExe);
        manager.SetEnabled(true);

        Assert.True(manager.IsEnabled());
        using (var key = Registry.CurrentUser.OpenSubKey(_registryTestRoot, writable: false))
        {
            Assert.NotNull(key);
            Assert.Equal($"\"{fakeExe}\"", key.GetValue(AutostartManager.ValueName));
            Assert.Null(key.GetValue(AutostartManager.LegacyValueName));
        }

        using (var key = Registry.CurrentUser.OpenSubKey(_registryTestRoot, writable: true))
        {
            Assert.NotNull(key);
            key.SetValue(AutostartManager.LegacyValueName, @"C:\Old\AntigravityQuotaTray.exe", RegistryValueKind.String);
        }

        manager.SetEnabled(false);

        Assert.False(manager.IsEnabled());
        using (var key = Registry.CurrentUser.OpenSubKey(_registryTestRoot, writable: false))
        {
            Assert.NotNull(key);
            Assert.Null(key.GetValue(AutostartManager.ValueName));
            Assert.Null(key.GetValue(AutostartManager.LegacyValueName));
        }
    }

    [Fact]
    public void Popups_DisplayExpectedHeadersAndTitles()
    {
        Exception? threadEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var popup = new PopupWindow(new AppSettings());
                Assert.Equal("Agent Quota", popup.Title);
                Assert.Contains("Agent Quota", FindTextBlocks(popup).Select(tb => tb.Text));

                var sessionEn = new SessionPopupWindow(AppLanguage.En);
                Assert.Equal(AppStrings.For(AppLanguage.En).SessionTitle, sessionEn.Title);
                Assert.Contains("Session Monitor", FindTextBlocks(sessionEn).Select(tb => tb.Text));

                var sessionPl = new SessionPopupWindow(AppLanguage.Pl);
                Assert.Equal(AppStrings.For(AppLanguage.Pl).SessionTitle, sessionPl.Title);
                Assert.Contains("Monitor sesji", FindTextBlocks(sessionPl).Select(tb => tb.Text));

                popup.Close();
                sessionEn.Close();
                sessionPl.Close();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadEx);
    }

    private static IEnumerable<TextBlock> FindTextBlocks(DependencyObject root)
    {
        if (root is TextBlock tb)
        {
            yield return tb;
        }

        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            foreach (var nested in FindTextBlocks(child))
            {
                yield return nested;
            }
        }
    }
}
