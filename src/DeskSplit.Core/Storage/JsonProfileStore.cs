using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskSplit.Core.Contracts;

namespace DeskSplit.Core.Storage;

/// <summary>
/// Persists user and default DeskSplit session profiles inside %LocalAppData%\DeskSplit
/// using indented JSON and atomic temp-file replacement.
/// </summary>
public sealed class JsonProfileStore : IProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _syncRoot = new();
    private readonly IDeskSplitLogger _logger;
    private readonly string _profilesFilePath;

    /// <summary>
    /// Initializes a JSON-backed profile store using <paramref name="baseDirectory"/>
    /// or <see cref="DeskSplitPaths.DefaultDataDirectory"/>.
    /// </summary>
    public JsonProfileStore(IDeskSplitLogger logger, string? baseDirectory = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _profilesFilePath = DeskSplitPaths.GetProfilesFilePath(baseDirectory);
    }

    /// <summary>
    /// Loads all saved profiles from disk. Returns an empty list if none exist yet or if reading fails.
    /// </summary>
    public IReadOnlyList<SessionProfile> LoadProfiles()
    {
        lock (_syncRoot)
        {
            return LoadProfilesInternal(out _);
        }
    }

    /// <summary>
    /// Creates or updates a profile by its <see cref="SessionProfile.Id"/> and writes atomically.
    /// </summary>
    public void SaveProfile(SessionProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_syncRoot)
        {
            List<SessionProfile> profiles = LoadProfilesInternal(out bool hadReadFailure);
            if (hadReadFailure)
            {
                _logger.Warning("Profiles", "Skipped saving profile because existing profiles.json could not be parsed cleanly.");
                return;
            }

            profile.UpdatedAtUtc = DateTimeOffset.UtcNow;

            int existingIndex = profiles.FindIndex(p =>
                string.Equals(p.Id, profile.Id, StringComparison.OrdinalIgnoreCase));

            if (existingIndex >= 0)
            {
                profiles[existingIndex] = profile;
            }
            else
            {
                profiles.Add(profile);
            }

            WriteProfilesAtomically(profiles);
            _logger.Info("Profiles", $"Saved profile '{profile.Name}' ({profile.Id}).");
        }
    }

    /// <summary>
    /// Deletes a profile by ID if present and persists the updated list atomically.
    /// </summary>
    public void DeleteProfile(string profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId))
        {
            return;
        }

        lock (_syncRoot)
        {
            List<SessionProfile> profiles = LoadProfilesInternal(out bool hadReadFailure);
            if (hadReadFailure)
            {
                _logger.Warning("Profiles", "Skipped deleting profile because existing profiles.json could not be parsed cleanly.");
                return;
            }

            int removedCount = profiles.RemoveAll(p =>
                string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

            if (removedCount > 0)
            {
                WriteProfilesAtomically(profiles);
                _logger.Info("Profiles", $"Deleted profile '{profileId}'.");
            }
        }
    }

    /// <summary>
    /// Seeds beginner-friendly default profiles ("Steam Link / Game + VLC Split",
    /// "Focus &amp; Coding", and "Meeting / Call") only when no saved profiles exist yet.
    /// </summary>
    public void EnsureDefaultProfiles()
    {
        lock (_syncRoot)
        {
            List<SessionProfile> existing = LoadProfilesInternal(out bool hadReadFailure);
            if (hadReadFailure)
            {
                // Avoid overwriting a user's file that failed to parse.
                _logger.Warning("Profiles", "Existing profiles.json could not be read; default profiles were not seeded.");
                return;
            }

            if (existing.Count > 0)
            {
                return;
            }

            DateTimeOffset now = DateTimeOffset.UtcNow;
            var defaults = new List<SessionProfile>
            {
                new()
                {
                    Id = "default-steam-link-vlc-split",
                    Name = "Steam Link / Game + VLC Split",
                    Description = "Keeps your game audible on the primary screen while isolating or placing VLC on your chosen secondary display.",
                    AudioRules = new List<AppAudioRule>
                    {
                        new("steam", AudioRuleAction.KeepAudible, 1.0f),
                        new("vlc", AudioRuleAction.LeaveUntouched, 0.25f)
                    },
                    WindowRules = new List<AppWindowRule>
                    {
                        new("vlc", WindowRuleAction.LeaveUntouched)
                    },
                    UpdatedAtUtc = now
                },
                new()
                {
                    Id = "default-focus-coding",
                    Name = "Focus & Coding",
                    Description = "Reduces distractions during deep work by keeping chat quiet and minimizing background apps you choose.",
                    AudioRules = new List<AppAudioRule>
                    {
                        new("Discord", AudioRuleAction.LeaveUntouched, 1.0f),
                        new("Spotify", AudioRuleAction.LeaveUntouched, 0.30f)
                    },
                    WindowRules = new List<AppWindowRule>
                    {
                        new("Discord", WindowRuleAction.LeaveUntouched)
                    },
                    UpdatedAtUtc = now
                },
                new()
                {
                    Id = "default-meeting-call",
                    Name = "Meeting / Call",
                    Description = "Keeps your call app audible while gently quieting media apps during meetings.",
                    AudioRules = new List<AppAudioRule>
                    {
                        new("ms-teams", AudioRuleAction.KeepAudible, 1.0f),
                        new("Zoom", AudioRuleAction.KeepAudible, 1.0f),
                        new("Spotify", AudioRuleAction.LeaveUntouched, 0.20f)
                    },
                    WindowRules = new List<AppWindowRule>
                    {
                        new("ms-teams", WindowRuleAction.RestoreVisible)
                    },
                    UpdatedAtUtc = now
                }
            };

            WriteProfilesAtomically(defaults);
            _logger.Info("Profiles", "Created 3 default beginner profiles ('Steam Link / Game + VLC Split', 'Focus & Coding', and 'Meeting / Call').");
        }
    }

    private List<SessionProfile> LoadProfilesInternal(out bool hadReadFailure)
    {
        hadReadFailure = false;

        if (!File.Exists(_profilesFilePath))
        {
            return new List<SessionProfile>();
        }

        try
        {
            string json = File.ReadAllText(_profilesFilePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<SessionProfile>();
            }

            List<SessionProfile>? loaded = JsonSerializer.Deserialize<List<SessionProfile>>(json, JsonOptions);
            return loaded ?? new List<SessionProfile>();
        }
        catch (Exception ex)
        {
            hadReadFailure = true;
            _logger.Error("Profiles", $"Failed to read profiles from '{_profilesFilePath}'.", ex);
            return new List<SessionProfile>();
        }
    }

    private void WriteProfilesAtomically(List<SessionProfile> profiles)
    {
        string? directory = Path.GetDirectoryName(_profilesFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tempPath = $"{_profilesFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            string json = JsonSerializer.Serialize(profiles, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _profilesFilePath, overwrite: true);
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
}
