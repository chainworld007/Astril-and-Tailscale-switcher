using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace TunnelSwitch.Core.Settings;

public interface ISettingsStore
{
    AppSettings Current { get; }

    event EventHandler<AppSettings>? Changed;

    void Save(AppSettings settings);
}

public interface IStateFile
{
    PersistedState Current { get; }

    void Update(Func<PersistedState, PersistedState> change);
}

/// <summary>
/// A JSON document on disk with an in-memory copy. A corrupt file is moved aside and replaced
/// by defaults so a bad edit never stops the app from starting.
/// </summary>
public class JsonDocumentStore<T>
    where T : class, new()
{
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly ILogger _logger;
    private T _current;

    public JsonDocumentStore(string? path, ILogger? logger = null)
    {
        _path = path;
        _logger = logger ?? NullLogger.Instance;
        _current = path is null ? new T() : Load(path);
    }

    public T Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public event EventHandler<T>? Changed;

    protected void Replace(Func<T, T> change)
    {
        T next;
        lock (_gate)
        {
            next = change(_current);
            if (_path is not null)
            {
                JsonFiles.WriteAtomic(_path, next);
            }
            _current = next;
        }

        Changed?.Invoke(this, next);
    }

    private T Load(string path)
    {
        if (!File.Exists(path))
        {
            return new T();
        }

        try
        {
            return JsonFiles.Read<T>(path) ?? new T();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            var aside = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmss}";
            _logger.LogWarning(ex, "{Path} is not valid JSON; moved it to {Aside} and using defaults", path, aside);
            File.Move(path, aside, overwrite: true);
            return new T();
        }
    }
}

public sealed class SettingsStore(string? path, ILogger<SettingsStore>? logger = null)
    : JsonDocumentStore<AppSettings>(path, logger), ISettingsStore
{
    public void Save(AppSettings settings) => Replace(_ => settings);
}

public sealed class StateFile(string? path, ILogger<StateFile>? logger = null)
    : JsonDocumentStore<PersistedState>(path, logger), IStateFile
{
    public void Update(Func<PersistedState, PersistedState> change) => Replace(change);
}
