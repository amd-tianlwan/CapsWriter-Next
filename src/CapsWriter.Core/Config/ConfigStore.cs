using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CapsWriter.Core.Config;

/// <summary>
/// Loads and saves config.json. Every change goes through <see cref="Update"/>, which works on a copy and swaps it in,
/// so readers can keep using the snapshot they hold. Writes are atomic and the previous file is kept in backup/.
/// </summary>
public sealed class ConfigStore
{
    public const int BackupsToKeep = 30;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Lock _gate = new();
    private volatile AppConfig _current;
    private CancellationTokenSource _service = new();

    public string FilePath { get; }
    public string BackupDir => Path.Combine(Path.GetDirectoryName(FilePath)!, "backup");

    /// <summary>The current settings. Treat as read-only; change them with <see cref="Update"/>.</summary>
    public AppConfig Current => _current;

    /// <summary>Raised after a change was saved, with the new snapshot.</summary>
    public event Action<AppConfig>? Changed;

    public Action<string>? Log { get; set; }

    private ConfigStore(string path, AppConfig config)
    {
        FilePath = path;
        config.Llm.ServiceLifetime = _service.Token;
        _current = config;
    }

    /// <summary>Reads the file, or starts from defaults when it does not exist (first run).</summary>
    public static ConfigStore Load(string path, Action<string>? log = null)
    {
        AppConfig config;
        if (File.Exists(path))
        {
            try
            {
                config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOptions) ?? new AppConfig();
            }
            catch (JsonException ex)
            {
                log?.Invoke($"config.json is not valid ({ex.Message}); keeping a copy and starting from defaults");
                File.Copy(path, path + $".broken-{DateTime.Now:yyyyMMdd-HHmmss}", true);
                config = new AppConfig();
            }
        }
        else
        {
            config = new AppConfig();
        }
        Normalize(config);
        return new ConfigStore(path, config) { Log = log };
    }

    /// <summary>Repairs values a hand-edited or older file may lack, and brings older files up to the current schema.</summary>
    private static void Normalize(AppConfig c)
    {
        c.General ??= new();
        c.Hotkeys ??= new();
        c.Microphone ??= new();
        // Files before schema 9 have no filterOtherVoices: it is on, as in a new file.
        c.Recognition ??= new();
        c.Llm ??= new();
        c.Llm.Codex ??= new();
        if (string.IsNullOrWhiteSpace(c.Llm.Codex.Model) || string.IsNullOrWhiteSpace(c.Llm.Codex.Effort))
            c.Llm.Codex = new();
        c.Llm.ChatModel = (c.Llm.ChatModel ?? "").Trim();
        // Files before schema 7 have no chat section and files before schema 10 no learned relations: every chat
        // starts as a colleague or a group, by its name, until its messages are read.
        c.Chat ??= new();
        c.Chat.Normalize();
        c.Output ??= new();
        // Files before schema 8 have no typeApps and keep the default list; their paste and pasteApps are not read.
        c.Output.TypeApps ??= [];
        c.Hotwords ??= new();
        c.Glossary ??= new();
        c.FileTranscription ??= new();
        c.Advanced ??= new();
        c.Retention ??= new();
        c.Retention.Normalize();
        c.Microphone.DevicePriority ??= [];
        c.Hotkeys.Bindings ??= [];
        c.Hotwords.Entries ??= [];
        c.Hotwords.Rules ??= [];
        c.Glossary.Entries ??= [];
        c.Glossary.Learned ??= [];
        c.Hotkeys.Bindings.RemoveAll(b => b.Action == HotkeyAction.Edit);
        c.SchemaVersion = AppConfig.CurrentSchemaVersion;
    }

    /// <summary>A store that keeps changes in memory only (tools and tests).</summary>
    public static ConfigStore Transient(AppConfig config)
    {
        var copy = Clone(config);
        Normalize(copy);
        return new ConfigStore("", copy);
    }

    public static AppConfig Clone(AppConfig config) =>
        JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(config, JsonOptions), JsonOptions)!;

    /// <summary>Applies a change to a copy of the settings, saves it and makes it current.</summary>
    public AppConfig Update(Action<AppConfig> change)
    {
        AppConfig next;
        CancellationTokenSource? previous = null;
        lock (_gate)
        {
            next = Clone(_current);
            change(next);
            Normalize(next);
            Save(next);
            if (_current.Llm.UseCodex != next.Llm.UseCodex)
            {
                previous = _service;
                _service = new();
            }
            next.Llm.ServiceLifetime = _service.Token;
            _current = next;
        }
        previous?.Cancel();
        previous?.Dispose();
        Changed?.Invoke(next);
        return next;
    }

    /// <summary>Replaces all settings (e.g. the settings window's OK button).</summary>
    public AppConfig Replace(AppConfig config) => Update(c =>
    {
        foreach (var p in typeof(AppConfig).GetProperties().Where(p => p.CanWrite))
            p.SetValue(c, p.GetValue(Clone(config)));
    });

    private void Save(AppConfig config)
    {
        if (FilePath.Length == 0)
            return;
        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, json, new System.Text.UTF8Encoding(false));

        if (File.Exists(FilePath))
        {
            if (File.ReadAllText(FilePath) == json)
            {
                File.Delete(temp);
                return;
            }
            Directory.CreateDirectory(BackupDir);
            var backup = Path.Combine(BackupDir, $"config-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
            File.Replace(temp, FilePath, backup, ignoreMetadataErrors: true);
            PruneBackups();
        }
        else
        {
            File.Move(temp, FilePath);
        }
    }

    private void PruneBackups()
    {
        try
        {
            foreach (var old in Directory.GetFiles(BackupDir, "config-*.json").OrderByDescending(f => f, StringComparer.Ordinal).Skip(BackupsToKeep))
                File.Delete(old);
        }
        catch (IOException ex)
        {
            Log?.Invoke($"Pruning config backups failed: {ex.Message}");
        }
    }
}
