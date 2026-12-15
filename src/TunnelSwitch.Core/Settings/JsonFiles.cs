using System.Text.Json;
using System.Text.Json.Serialization;

namespace TunnelSwitch.Core.Settings;

public static class JsonFiles
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static T? Read<T>(string path)
    {
        var json = File.ReadAllText(path);
        var value = JsonSerializer.Deserialize<T>(json, Options);
        return value switch
        {
            AppSettings settings => (T)(object)settings.Normalize(),
            PersistedState state => (T)(object)state.Normalize(),
            _ => value,
        };
    }

    public static void WriteAtomic<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}
