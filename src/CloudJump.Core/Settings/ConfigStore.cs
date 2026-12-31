using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CloudJump.Core.Settings;

/// <summary>
/// Where a load came from.
/// </summary>
public enum ConfigLoadStatus
{
    /// <summary>Loaded a valid settings file.</summary>
    Loaded,
    /// <summary>No file existed; defaults returned.</summary>
    Defaults,
    /// <summary>File was corrupted; it was renamed to .corrupt and defaults returned.</summary>
    CorruptRecovered,
}

/// <summary>
/// Load result from <see cref="ConfigStore.Load"/>.
/// </summary>
public sealed class ConfigLoadResult
{
    public ConfigLoadStatus Status { get; }
    public AppSettings Settings { get; }
    public string? CorruptFilePath { get; }

    internal ConfigLoadResult(ConfigLoadStatus status, AppSettings settings, string? corruptFilePath)
    {
        Status = status;
        Settings = settings;
        CorruptFilePath = corruptFilePath;
    }
}

/// <summary>
/// Result of a <see cref="ConfigStore.Save"/> call.
/// </summary>
public sealed class ConfigSaveResult
{
    public bool Success { get; }
    public string? Error { get; }

    internal ConfigSaveResult(bool success, string? error)
    {
        Success = success;
        Error = error;
    }
}

/// <summary>
/// Loads and saves <see cref="AppSettings"/> as JSON under an injectable base
/// directory. Production default is the user's application-data directory
/// (Windows: %APPDATA%\CloudJump\settings.json).
///
/// Guarantees:
/// - Missing fields fall back to defaults (JSON merge over a defaults object).
/// - Invalid values produce clear validation errors; <see cref="Load"/> does not
///   crash on malformed JSON.
/// - Saves are atomic: write to a temp file, then move into place, so a crash
///   never leaves a partial settings file.
/// - A corrupted file is renamed to <c>settings.json.corrupt</c>, defaults are
///   returned, and the event is logged.
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // Missing properties deserialize to their defaults; unknown properties
        // are ignored rather than failing.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // Enum values are stored and read as their string names (e.g. "Drive", "Small").
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _basePath;
    private readonly string _settingsPath;
    private readonly ILogger<ConfigStore> _logger;

    /// <summary>
    /// Creates a store rooted at the given base directory. The directory is
    /// created on first save.
    /// </summary>
    public ConfigStore(string basePath, ILogger<ConfigStore>? logger = null)
    {
        _basePath = Path.GetFullPath(basePath);
        _settingsPath = Path.Combine(_basePath, "settings.json");
        _logger = logger ?? NullLogger<ConfigStore>.Instance;
    }

    /// <summary>
    /// Creates a store rooted at the production default location
    /// (%APPDATA%\CloudJump on Windows).
    /// </summary>
    public static ConfigStore CreateProductionDefault(ILogger<ConfigStore>? logger = null)
    {
        string appData = Environment.GetEnvironmentVariable("APPDATA")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CloudJump");
        return new ConfigStore(Path.Combine(appData, "CloudJump"), logger);
    }

    /// <summary>Base directory this store reads and writes under.</summary>
    public string BasePath => _basePath;

    /// <summary>Path of the settings file.</summary>
    public string SettingsPath => _settingsPath;

    /// <summary>
    /// Loads settings. Missing file → defaults. Corrupted file → renamed to
    /// .corrupt, defaults returned, logged. Never throws on bad file content.
    /// </summary>
    public ConfigLoadResult Load()
    {
        if (!File.Exists(_settingsPath))
        {
            _logger.LogDebug("No settings file at {Path}; using defaults.", _settingsPath);
            return new ConfigLoadResult(ConfigLoadStatus.Defaults, AppSettings.CreateDefault(), null);
        }

        string content;
        try
        {
            content = File.ReadAllText(_settingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex,
                "Could not read settings file {Path} ({Message}); using defaults.",
                _settingsPath, ex.Message);
            return new ConfigLoadResult(ConfigLoadStatus.Defaults, AppSettings.CreateDefault(), null);
        }

        AppSettings? parsed;
        try
        {
            parsed = ParseSettings(content);
        }
        catch (JsonException)
        {
            return RecoverCorruptFile("unreadable JSON");
        }

        if (parsed is null)
        {
            return RecoverCorruptFile("missing settings object");
        }

        var validation = SettingsValidator.Validate(parsed);
        if (!validation.IsValid)
        {
            // Invalid values (not unparseable JSON): fall back to defaults but
            // keep the file in place and log the specific problems.
            _logger.LogWarning(
                "Settings at {Path} failed validation; using defaults for invalid fields." +
                " Errors: {Errors}",
                _settingsPath, string.Join("; ", validation.Errors));
            var defaults = AppSettings.CreateDefault();
            ApplyValidSubset(defaults, parsed);
            return new ConfigLoadResult(ConfigLoadStatus.Loaded, defaults, null);
        }

        _logger.LogDebug("Loaded settings from {Path}.", _settingsPath);
        return new ConfigLoadResult(ConfigLoadStatus.Loaded, parsed, null);
    }

    /// <summary>
    /// Atomically saves settings: writes to a temp file in the same directory,
    /// flushes it to disk, then moves it over the target. A failure at any step
    /// leaves the previous settings file (or none) intact — never a partial file.
    /// </summary>
    public ConfigSaveResult Save(AppSettings settings)
    {
        var validation = SettingsValidator.Validate(settings);
        if (!validation.IsValid)
        {
            return new ConfigSaveResult(false,
                "Settings are invalid and were not saved: " + string.Join("; ", validation.Errors));
        }

        try
        {
            Directory.CreateDirectory(_basePath);
            string tempPath = _settingsPath + ".tmp";

            // Remove any stale temp file from a previously interrupted save.
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }

            File.WriteAllText(tempPath, JsonSerializer.Serialize(settings, JsonOptions));

            // Force the bytes to stable storage before the move.
            using (var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read))
            {
                fs.Flush(true);
            }

            if (File.Exists(_settingsPath))
            {
                File.Move(tempPath, _settingsPath, overwrite: true);
            }
            else
            {
                File.Move(tempPath, _settingsPath);
            }

            _logger.LogDebug("Saved settings to {Path}.", _settingsPath);
            return new ConfigSaveResult(true, null);
        }
        catch (Exception ex)
        {
            // Best-effort cleanup of the temp file; the target is untouched.
            try
            {
                string tempPath = _settingsPath + ".tmp";
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (IOException)
            {
                // Ignore cleanup failures; report the primary error.
            }

            _logger.LogError(ex, "Failed to save settings to {Path}.", _settingsPath);
            return new ConfigSaveResult(false, ex.Message);
        }
    }

    /// <summary>
    /// Parses settings JSON, applying defaults for any missing fields. A null or
    /// empty document yields a defaults object.
    /// </summary>
    internal static AppSettings? ParseSettings(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return AppSettings.CreateDefault();
        }

        AppSettings? parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
        if (parsed is null)
        {
            // The document parsed but produced no object (e.g. it was "null").
            return null;
        }

        // Missing sub-objects or missing scalar fields fall back to their
        // defaults. Deserialization already does this for value types and
        // nullable-reference types via their property initializers, but a JSON
        // document that explicitly sets a section to null must be repaired.
        if (parsed.Connections is null) parsed.Connections = new ConnectionSettings();
        if (parsed.Connections.LastTestResults is null) parsed.Connections.LastTestResults = new ConnectionTestResults();
        if (parsed.Mode is null) parsed.Mode = new ModeSettings();
        if (parsed.Voice is null) parsed.Voice = new VoiceSettings();
        if (parsed.General is null) parsed.General = new GeneralSettings();

        // V1.1 migration: settings written before the Connections section carried
        // the LLM endpoint/model under "Provider". Adopt those legacy values only
        // when the Connections section is still at its defaults, so an explicit
        // Connections block always wins.
        MigrateLegacyProvider(json, parsed);

        return parsed;
    }

    /// <summary>
    /// One-time migration from the legacy "Provider" settings section (V1.0) to
    /// the "Connections" section (V1.1). Legacy BaseUrl/Model are adopted into
    /// Connections.LlmEndpoint/LlmModel only when those are still at defaults.
    /// Legacy ApiKeyEnvVar is NOT migrated: DPAPI-stored keys (entered in the
    /// UI) replaced env-var key entry as the primary mechanism.
    /// </summary>
    private static void MigrateLegacyProvider(string json, AppSettings parsed)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root
                || root["Provider"] is not System.Text.Json.Nodes.JsonObject legacy)
            {
                return;
            }

            var defaults = new ConnectionSettings();
            if (legacy.TryGetPropertyValue("BaseUrl", out var baseUrlNode)
                && baseUrlNode is System.Text.Json.Nodes.JsonValue
                && baseUrlNode.GetValueKind() == System.Text.Json.JsonValueKind.String
                && (string?)baseUrlNode is { } baseUrl
                && !string.IsNullOrWhiteSpace(baseUrl)
                && parsed.Connections.LlmEndpoint == defaults.LlmEndpoint)
            {
                parsed.Connections.LlmEndpoint = baseUrl;
            }

            if (legacy.TryGetPropertyValue("Model", out var modelNode)
                && modelNode is System.Text.Json.Nodes.JsonValue
                && modelNode.GetValueKind() == System.Text.Json.JsonValueKind.String
                && (string?)modelNode is { } model
                && !string.IsNullOrWhiteSpace(model)
                && parsed.Connections.LlmModel == defaults.LlmModel)
            {
                parsed.Connections.LlmModel = model;
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // Root was not a JSON object (already handled upstream); nothing to migrate.
        }
    }

    /// <summary>
    /// Starts from defaults and adopts each individually-valid candidate field,
    /// so a partially-invalid file keeps its valid portion instead of discarding
    /// everything. Enum fields are adopted only when they are a legal value;
    /// URL/string fields only when well-formed; numeric fields only when in range.
    /// </summary>
    private static void ApplyValidSubset(AppSettings defaults, AppSettings candidate)
    {
        // Connections — each field adopted independently when valid.
        // NOTE: LastTestResults is diagnostic-only and is NOT adopted here; a
        // partially-invalid file resets test status to "Not tested".
        if (IsValidUrl(candidate.Connections.LlmEndpoint)) defaults.Connections.LlmEndpoint = candidate.Connections.LlmEndpoint;
        if (!string.IsNullOrWhiteSpace(candidate.Connections.LlmModel)) defaults.Connections.LlmModel = candidate.Connections.LlmModel;
        if (IsValidUrl(candidate.Connections.TtsEndpoint)) defaults.Connections.TtsEndpoint = candidate.Connections.TtsEndpoint;
        if (IsValidEnvVarName(candidate.Connections.ApiKeyEnvVar)) defaults.Connections.ApiKeyEnvVar = candidate.Connections.ApiKeyEnvVar;
        if (IsAllowedReasoningEffort(candidate.Connections.ReasoningEffort)) defaults.Connections.ReasoningEffort = candidate.Connections.ReasoningEffort;
        if (candidate.Connections.TimeoutSeconds > 0) defaults.Connections.TimeoutSeconds = candidate.Connections.TimeoutSeconds;

        // Mode — enum: adopt only when it is a defined member.
        if (System.Enum.IsDefined(typeof(SessionMode), candidate.Mode.DefaultMode))
        {
            defaults.Mode.DefaultMode = candidate.Mode.DefaultMode;
        }

        // Voice — enum + URLs + strings.
        if (System.Enum.IsDefined(typeof(WhisperModel), candidate.Voice.Model))
        {
            defaults.Voice.Model = candidate.Voice.Model;
        }
        if (!string.IsNullOrWhiteSpace(candidate.Voice.PttHotkey)) defaults.Voice.PttHotkey = candidate.Voice.PttHotkey;
        // SttLanguage: any string is acceptable (empty = auto-detect), so adopt as-is.
        defaults.Voice.SttLanguage = candidate.Voice.SttLanguage;
        if (IsValidUrl(candidate.Voice.SttEndpoint)) defaults.Voice.SttEndpoint = candidate.Voice.SttEndpoint;

        // General — bool adopted as-is; log level only when a known value.
        defaults.General.StartWithWindows = candidate.General.StartWithWindows;
        defaults.General.CoordinateInputEnabled = candidate.General.CoordinateInputEnabled;
        if (IsKnownLogLevel(candidate.General.LogLevel)) defaults.General.LogLevel = candidate.General.LogLevel;

        // UpdateCheckEnabled — bool adopted as-is.
        defaults.UpdateCheckEnabled = candidate.UpdateCheckEnabled;
    }

    private static bool IsValidUrl(string value)
        => !string.IsNullOrWhiteSpace(value)
           && Uri.TryCreate(value, UriKind.Absolute, out var uri)
           && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static bool IsValidEnvVarName(string value)
        => !string.IsNullOrWhiteSpace(value)
           && value.All(ch => char.IsLetterOrDigit(ch) || ch == '_');

    private static bool IsAllowedReasoningEffort(string value)
        => value is not null
           && value.Trim() is not ""
           && value.Trim() is { Length: > 0 }
           && "none low medium high".Split(' ').Contains(value.Trim(), StringComparer.OrdinalIgnoreCase);

    private static bool IsKnownLogLevel(string value)
        => value is not null
           && new[] { "Trace", "Debug", "Information", "Warning", "Error", "Critical", "None" }
              .Contains(value, StringComparer.OrdinalIgnoreCase);

    private ConfigLoadResult RecoverCorruptFile(string reason)
    {
        string corruptPath = _settingsPath + ".corrupt";
        try
        {
            // Remove a previous corrupt snapshot so the newest one wins.
            if (File.Exists(corruptPath))
            {
                File.Delete(corruptPath);
            }
            File.Move(_settingsPath, corruptPath);
            _logger.LogError(
                "Settings file {Path} is corrupted ({Reason}); renamed to {Corrupt} and using defaults.",
                _settingsPath, reason, corruptPath);
            return new ConfigLoadResult(ConfigLoadStatus.CorruptRecovered,
                AppSettings.CreateDefault(), corruptPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex,
                "Settings file {Path} is corrupted ({Reason}) and could not be renamed; " +
                " using defaults and leaving the file in place.",
                _settingsPath, reason);
            return new ConfigLoadResult(ConfigLoadStatus.CorruptRecovered,
                AppSettings.CreateDefault(), _settingsPath);
        }
    }
}
