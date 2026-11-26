using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace StatusRelay.Core.Configuration;

/// <summary>What the admin screen has added, on top of the config files.</summary>
public sealed class ManagedDocument
{
    public List<SourceDefinition> Sources { get; set; } = [];
    public List<ChannelDefinition> Channels { get; set; } = [];
    public List<ConnectionDefinition> Connections { get; set; } = [];

    /// <summary>Security advisory settings. When saved here, they replace the config file's Advisories section.</summary>
    public AdvisoryOptions? Advisories { get; set; }
}

/// <summary>
/// Sources, channels and connections saved through the admin screen. They live in managed-config.json in the
/// data folder, with secrets encrypted, and are added to the options on top of the config files, so the rest
/// of the app can't tell the difference. An id in a config file wins, and that entry is read-only here.
/// </summary>
public sealed class ManagedConfig : IPostConfigureOptions<StatusRelayOptions>, IOptionsChangeTokenSource<StatusRelayOptions>
{
    private const string EncryptedPrefix = "enc:";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly IDataProtector _protector;
    private readonly object _lock = new();
    // Saves wait their turn without holding a thread; the lock above only guards the document in memory.
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private ManagedDocument? _document;
    private string? _problem;
    private CancellationTokenSource _changed = new();
    private long _version;
    private readonly Func<IOptionsMonitor<StatusRelayOptions>>? _monitor;

    public ManagedConfig(string path, IDataProtectionProvider protection, Func<IOptionsMonitor<StatusRelayOptions>>? monitor = null)
    {
        _path = path;
        _protector = protection.CreateProtector("StatusRelay.ManagedConfig.v1");
        _monitor = monitor;
    }

    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken()
    {
        lock (_lock) return new CancellationChangeToken(_changed.Token);
    }

    /// <summary>Set when the file can't be read. Saving is then refused, so a damaged file is never overwritten.</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                Load();
                return _problem;
            }
        }
    }

    /// <summary>A copy with secrets readable, for the app's own use.</summary>
    public ManagedDocument Read()
    {
        lock (_lock) return Clone(Load());
    }

    public void PostConfigure(string? name, StatusRelayOptions options)
    {
        ManagedDocument document;
        lock (_lock)
        {
            // Taken together with the document, so the version always describes what these options hold.
            options.ManagedVersion = _version;
            document = Clone(Load());
        }
        AddMissing(options.Sources, document.Sources, s => s.EffectiveId);
        AddMissing(options.Channels, document.Channels, c => c.EffectiveId);
        AddMissing(options.Connections, document.Connections, c => c.EffectiveId);
        if (document.Advisories is not null) options.Advisories = document.Advisories;
    }

    private static void AddMissing<T>(List<T> target, List<T> extra, Func<T, string> id)
    {
        var seen = target.Select(id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        target.AddRange(extra.Where(e => seen.Add(id(e))));
    }

    /// <summary>Applies a change and saves it. Options pick it up straight away, as with an edited config file.</summary>
    public async Task UpdateAsync(Action<ManagedDocument> change, CancellationToken ct = default)
    {
        long saved;
        await _saveGate.WaitAsync(ct);
        try
        {
            ManagedDocument updated;
            lock (_lock)
            {
                var document = Load();
                if (_problem is not null) throw new InvalidOperationException(_problem);
                updated = Clone(document);
            }
            change(updated);

            // Only one save runs at a time, so the file can be written outside the lock; readers keep the old
            // document until the new one is safely on disk.
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(Encrypt(updated), Json), ct);
            await ReplaceFileAsync(temp, _path, ct);

            lock (_lock)
            {
                _document = updated;
                saved = ++_version;
            }
        }
        finally
        {
            _saveGate.Release();
        }
        Signal();
        await WaitUntilInEffectAsync(saved, ct);
    }

    /// <summary>On Windows, something like antivirus can hold a just-written file open for a moment, so a replace is tried a few times.</summary>
    private static async Task ReplaceFileAsync(string from, string to, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is UnauthorizedAccessException or IOException)
            {
                await Task.Delay(50, ct);
            }
        }
    }

    private void Signal()
    {
        CancellationTokenSource previous;
        lock (_lock)
        {
            previous = _changed;
            _changed = new CancellationTokenSource();
        }
        previous.Cancel();
    }

    /// <summary>
    /// Another thread may be building options from the old settings at the moment of saving. The options system
    /// would then keep that old copy until the next change, so signal again until the new settings are in use.
    /// </summary>
    private async Task WaitUntilInEffectAsync(long saved, CancellationToken ct)
    {
        if (_monitor is null) return;
        var monitor = _monitor();
        for (var attempt = 0; attempt < 200 && monitor.CurrentValue.ManagedVersion < saved; attempt++)
        {
            await Task.Delay(10, ct);
            Signal();
        }
    }

    private ManagedDocument Load()
    {
        if (_document is not null) return _document;
        _document = new ManagedDocument();
        if (!File.Exists(_path)) return _document;

        try
        {
            _document = Decrypt(JsonSerializer.Deserialize<ManagedDocument>(File.ReadAllText(_path), Json) ?? new ManagedDocument());
        }
        catch (JsonException)
        {
            _problem = $"The saved settings in {Path.GetFileName(_path)} are damaged, so they were not loaded. Fix or remove the file.";
        }
        return _document;
    }

    private static ManagedDocument Clone(ManagedDocument document)
    {
        var copy = JsonSerializer.Deserialize<ManagedDocument>(JsonSerializer.Serialize(document, Json), Json)!;
        // The options code looks up settings without regard to case; JSON gives back a plain dictionary.
        foreach (var s in copy.Sources) s.Settings = new(s.Settings, StringComparer.OrdinalIgnoreCase);
        foreach (var c in copy.Channels) c.Settings = new(c.Settings, StringComparer.OrdinalIgnoreCase);
        foreach (var c in copy.Connections) c.Settings = new(c.Settings, StringComparer.OrdinalIgnoreCase);
        return copy;
    }

    private ManagedDocument Encrypt(ManagedDocument document)
    {
        var copy = Clone(document);
        Transform(copy, Protect);
        return copy;
    }

    private ManagedDocument Decrypt(ManagedDocument document)
    {
        var copy = Clone(document);
        Transform(copy, Unprotect);
        return copy;
    }

    private static void Transform(ManagedDocument document, Func<string, string> secret)
    {
        void Settings(Dictionary<string, string> settings)
        {
            foreach (var key in settings.Keys.Where(YamlConfig.LooksSecret).ToList()) settings[key] = secret(settings[key]);
        }

        foreach (var s in document.Sources) Settings(s.Settings);
        foreach (var c in document.Connections) Settings(c.Settings);
        foreach (var c in document.Channels)
        {
            Settings(c.Settings);
            if (!string.IsNullOrEmpty(c.Url)) c.Url = secret(c.Url);
        }
        if (document.Advisories is { NvdApiKey: { Length: > 0 } key } advisories) advisories.NvdApiKey = secret(key);
    }

    /// <summary>References such as env:NAME hold no secret, so they stay readable in the file.</summary>
    private string Protect(string value) => YamlConfig.IsReference(value) || value.Length == 0 ? value : EncryptedPrefix + _protector.Protect(value);

    private string Unprotect(string value)
    {
        if (!value.StartsWith(EncryptedPrefix, StringComparison.Ordinal)) return value;
        try
        {
            return _protector.Unprotect(value[EncryptedPrefix.Length..]);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // The keys in the data folder were lost. Shows up as a problem on the channel, and can be entered again.
            return SecretValue.UnreadablePrefix;
        }
    }
}
