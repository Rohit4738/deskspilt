using DeskSplit.Core.Contracts;

namespace DeskSplit.Core.Storage;

/// <summary>
/// Centralizes all user-mode storage paths strictly inside %LocalAppData%\DeskSplit
/// (or an injected base directory for isolated unit testing).
/// </summary>
public static class DeskSplitPaths
{
    private const string AppFolderName = "DeskSplit";

    /// <summary>
    /// Default local application data directory for DeskSplit.
    /// </summary>
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppFolderName);

    /// <summary>
    /// Resolves the active base directory, defaulting to <see cref="DefaultDataDirectory"/>.
    /// </summary>
    public static string ResolveBaseDirectory(string? baseDirectory = null)
    {
        return string.IsNullOrWhiteSpace(baseDirectory)
            ? DefaultDataDirectory
            : Path.GetFullPath(baseDirectory);
    }

    /// <summary>
    /// Returns the directory where DeskSplit writes local diagnostic logs.
    /// </summary>
    public static string GetLogsDirectory(string? baseDirectory = null) =>
        Path.Combine(ResolveBaseDirectory(baseDirectory), "logs");

    /// <summary>
    /// Returns the JSON file path for saved DeskSplit session profiles.
    /// </summary>
    public static string GetProfilesFilePath(string? baseDirectory = null) =>
        Path.Combine(ResolveBaseDirectory(baseDirectory), "profiles.json");

    /// <summary>
    /// Returns the JSON file path for the active or pending rollback journal.
    /// </summary>
    public static string GetJournalFilePath(string? baseDirectory = null) =>
        Path.Combine(ResolveBaseDirectory(baseDirectory), "journal.json");

    /// <summary>
    /// Returns the archive directory for completed rollback journal snapshots.
    /// </summary>
    public static string GetJournalArchiveDirectory(string? baseDirectory = null) =>
        Path.Combine(ResolveBaseDirectory(baseDirectory), "journal-history");

    /// <summary>
    /// Safely deletes only DeskSplit's own data directory so uninstall or reset leaves zero footprint.
    /// Refuses to delete drive roots or standard Windows/user directories.
    /// </summary>
    public static OperationResult ResetAllDeskSplitData(string? baseDirectory = null)
    {
        try
        {
            string targetDirectory = NormalizePath(ResolveBaseDirectory(baseDirectory));

            if (!IsSafeToDeleteDirectory(targetDirectory))
            {
                return new OperationResult(
                    Success: false,
                    Message: $"Refused to delete '{targetDirectory}' because it is not a dedicated DeskSplit data directory.");
            }

            if (!Directory.Exists(targetDirectory))
            {
                return new OperationResult(
                    Success: true,
                    Message: "No DeskSplit data directory was found; nothing to clean up.");
            }

            Directory.Delete(targetDirectory, recursive: true);

            return new OperationResult(
                Success: true,
                Message: $"Removed all DeskSplit data from '{targetDirectory}'.");
        }
        catch (Exception ex)
        {
            return new OperationResult(
                Success: false,
                Message: $"Could not remove DeskSplit data directory: {ex.Message}",
                Error: ex);
        }
    }

    private static bool IsSafeToDeleteDirectory(string normalizedTarget)
    {
        if (string.IsNullOrWhiteSpace(normalizedTarget))
        {
            return false;
        }

        string? root = Path.GetPathRoot(normalizedTarget);
        if (root is not null &&
            string.Equals(normalizedTarget, NormalizePath(root), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string[] protectedFolders =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.GetTempPath()
        };

        foreach (string folder in protectedFolders)
        {
            if (!string.IsNullOrWhiteSpace(folder) &&
                string.Equals(normalizedTarget, NormalizePath(folder), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // When using the default location, enforce that we are strictly targeting %LocalAppData%\DeskSplit.
        string defaultDir = NormalizePath(DefaultDataDirectory);
        string localAppData = NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (normalizedTarget.StartsWith(localAppData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(normalizedTarget, defaultDir, StringComparison.OrdinalIgnoreCase) &&
            !normalizedTarget.StartsWith(defaultDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            // Allow isolated test folders if located under Temp (which may itself live under LocalAppData).
            string tempDir = NormalizePath(Path.GetTempPath());
            if (!normalizedTarget.StartsWith(tempDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
