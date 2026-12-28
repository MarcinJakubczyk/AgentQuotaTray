using System.IO;

namespace AgentQuotaTray.Services;

public sealed record AppDataMigrationResult(
    IReadOnlyList<string> MigratedFiles,
    IReadOnlyList<string> Errors)
{
    public bool HasMigratedFiles => MigratedFiles.Count > 0;
}

public static class AppDataMigrator
{
    internal const string CurrentFolderName = "AgentQuotaTray";
    internal const string LegacyFolderName = "AntigravityQuotaTray";

    public static string DefaultDirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        CurrentFolderName);

    public static string LegacyDirectoryPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        LegacyFolderName);

    public static AppDataMigrationResult MigrateFromLegacy(
        string? targetDirectoryPath = null,
        string? legacyDirectoryPath = null)
    {
        var target = Path.GetFullPath(targetDirectoryPath ?? DefaultDirectoryPath);
        var legacy = Path.GetFullPath(legacyDirectoryPath ?? LegacyDirectoryPath);

        if (!Directory.Exists(legacy) ||
            string.Equals(target, legacy, StringComparison.OrdinalIgnoreCase))
        {
            return new AppDataMigrationResult([], []);
        }

        var migrated = new List<string>();
        var errors = new List<string>();

        MigrateFile(legacy, target, "settings.json", migrated, errors);
        MigrateFile(legacy, target, "history.jsonl", migrated, errors);
        MigrateLinks(legacy, target, migrated, errors);

        return new AppDataMigrationResult(migrated, errors);
    }

    private static void MigrateFile(
        string legacyDirectory,
        string targetDirectory,
        string fileName,
        List<string> migrated,
        List<string> errors)
    {
        var sourcePath = Path.Combine(legacyDirectory, fileName);
        var targetPath = Path.Combine(targetDirectory, fileName);

        if (!File.Exists(sourcePath) || File.Exists(targetPath))
        {
            return;
        }

        var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(targetDirectory);
            File.Copy(sourcePath, tempPath, overwrite: true);
            File.Move(tempPath, targetPath, overwrite: false);
            migrated.Add(fileName);
        }
        catch (IOException) when (File.Exists(targetPath))
        {
            // Another startup or store instance created the target file concurrently.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"{fileName}: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static void MigrateLinks(
        string legacyDirectory,
        string targetDirectory,
        List<string> migrated,
        List<string> errors)
    {
        var legacyLinksDir = Path.Combine(legacyDirectory, "links");
        if (!Directory.Exists(legacyLinksDir))
        {
            return;
        }

        string[] linkFiles;
        try
        {
            linkFiles = Directory.GetFiles(legacyLinksDir, "*.json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"links: {ex.Message}");
            return;
        }

        if (linkFiles.Length == 0)
        {
            return;
        }

        var targetLinksDir = Path.Combine(targetDirectory, "links");
        foreach (var sourcePath in linkFiles)
        {
            var fileName = Path.GetFileName(sourcePath);
            var targetPath = Path.Combine(targetLinksDir, fileName);
            if (File.Exists(targetPath))
            {
                continue;
            }

            var tempPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                Directory.CreateDirectory(targetLinksDir);
                File.Copy(sourcePath, tempPath, overwrite: true);
                File.Move(tempPath, targetPath, overwrite: false);
                migrated.Add(Path.Combine("links", fileName));
            }
            catch (IOException) when (File.Exists(targetPath))
            {
                // Target link appeared concurrently.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{Path.Combine("links", fileName)}: {ex.Message}");
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
