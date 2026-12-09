using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskSplit.Core.Contracts;
using DeskSplit.Core.Storage;

namespace DeskSplit.Core.Recovery;

/// <summary>
/// Persists DeskSplit's rollback journal atomically inside %LocalAppData%\DeskSplit
/// and archives completed sessions to journal-history for troubleshooting.
/// </summary>
public sealed class JsonRecoveryJournalStore : IRecoveryJournalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(),
            new NintJsonConverter()
        }
    };

    private readonly object _syncRoot = new();
    private readonly IDeskSplitLogger _logger;
    private readonly string _journalFilePath;
    private readonly string _archiveDirectory;

    /// <summary>
    /// Initializes a JSON-backed recovery journal store using <paramref name="baseDirectory"/>
    /// or <see cref="DeskSplitPaths.DefaultDataDirectory"/>.
    /// </summary>
    public JsonRecoveryJournalStore(IDeskSplitLogger logger, string? baseDirectory = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _journalFilePath = DeskSplitPaths.GetJournalFilePath(baseDirectory);
        _archiveDirectory = DeskSplitPaths.GetJournalArchiveDirectory(baseDirectory);
    }

    /// <summary>
    /// Loads the current active or pending rollback journal from disk, or returns null if none exists.
    /// </summary>
    public RecoveryJournal? LoadActiveOrPendingJournal()
    {
        lock (_syncRoot)
        {
            if (!File.Exists(_journalFilePath))
            {
                return null;
            }

            try
            {
                string json = File.ReadAllText(_journalFilePath, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(json))
                {
                    return null;
                }

                return JsonSerializer.Deserialize<RecoveryJournal>(json, JsonOptions);
            }
            catch (Exception ex)
            {
                // Never delete or repair a corrupt journal automatically; log clearly for diagnosis.
                _logger.Error("Recovery", $"Failed to load recovery journal from '{_journalFilePath}'.", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// Atomically persists the rollback journal before an OS change is applied.
    /// </summary>
    public void SaveJournal(RecoveryJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);

        lock (_syncRoot)
        {
            WriteJsonAtomically(_journalFilePath, journal);
        }
    }

    /// <summary>
    /// Saves an archived snapshot of <paramref name="journal"/> into journal-history
    /// and removes the active journal.json file.
    /// </summary>
    public void ArchiveAndClearJournal(RecoveryJournal journal)
    {
        ArgumentNullException.ThrowIfNull(journal);

        lock (_syncRoot)
        {
            Directory.CreateDirectory(_archiveDirectory);

            string safeSessionId = string.IsNullOrWhiteSpace(journal.SessionId)
                ? Guid.NewGuid().ToString("N")
                : journal.SessionId;
            string archiveFileName = $"journal_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmssfff}_{safeSessionId}.json";
            string archivePath = Path.Combine(_archiveDirectory, archiveFileName);

            WriteJsonAtomically(archivePath, journal);

            if (File.Exists(_journalFilePath))
            {
                File.Delete(_journalFilePath);
            }

            _logger.Info("Recovery", $"Archived journal for session '{journal.ProfileName}' ({safeSessionId}) to '{archiveFileName}'.");
        }
    }

    private static void WriteJsonAtomically(string targetPath, RecoveryJournal journal)
    {
        string? directory = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(journal, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, targetPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    /// <summary>
    /// Enables System.Text.Json serialization of native window handles (<see cref="nint"/>).
    /// </summary>
    private sealed class NintJsonConverter : JsonConverter<nint>
    {
        public override nint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long numericValue))
            {
                return (nint)numericValue;
            }

            if (reader.TokenType == JsonTokenType.String &&
                long.TryParse(reader.GetString(), out long parsedValue))
            {
                return (nint)parsedValue;
            }

            throw new JsonException("Invalid nint value in recovery journal.");
        }

        public override void Write(Utf8JsonWriter writer, nint value, JsonSerializerOptions options)
        {
            writer.WriteNumberValue((long)value);
        }
    }
}
