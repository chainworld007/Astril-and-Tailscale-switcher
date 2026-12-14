using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting;
using TunnelSwitch.Core.Switching;

namespace TunnelSwitch.App.Hosting;

/// <summary>Use the same restricted event schema for the JSON Lines file and the session export.</summary>
public sealed class ActivityTimeline : ILogEventSink, ITextFormatter
{
    private const int Capacity = 1500;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly Queue<IReadOnlyDictionary<string, object?>> _recent = new();
    private long _dropped;

    public object Snapshot()
    {
        lock (_recent)
        {
            return new { dropped = _dropped, events = _recent.ToArray() };
        }
    }

    public void Emit(LogEvent logEvent)
    {
        if (Project(logEvent) is not { } row) return;
        lock (_recent)
        {
            if (_recent.Count == Capacity)
            {
                _recent.Dequeue();
                _dropped++;
            }
            _recent.Enqueue(row);
        }
    }

    public void Format(LogEvent logEvent, TextWriter output)
    {
        if (Project(logEvent) is { } row) output.WriteLine(JsonSerializer.Serialize(row, Json));
    }

    private static IReadOnlyDictionary<string, object?>? Project(LogEvent logEvent)
    {
        if (!logEvent.Properties.TryGetValue("Event", out var value) || value is not ScalarValue { Value: TraceKind })
            return null;

        var row = new Dictionary<string, object?>
        {
            ["at"] = logEvent.Timestamp,
            ["level"] = logEvent.Level,
        };
        // Never include messages, scopes as text, exceptions, command arguments, peer IDs or addresses.
        // Only application-defined labels and version numbers may pass through as strings.
        foreach (var (key, property) in logEvent.Properties)
        {
            if (property is not ScalarValue scalar) continue;
            if (scalar.Value is Enum or bool or int or long or double ||
                (key is "SwitchId" or "SessionId" or "ActiveSwitchId" && scalar.Value is Guid) ||
                (key is "StageName" or "StepName" or "FailedStage" or "Probe" or
                    "AppVersion" or "WindowsVersion" or "RuntimeVersion" && scalar.Value is string))
            {
                row[JsonNamingPolicy.CamelCase.ConvertName(key)] = scalar.Value;
            }
        }
        if (logEvent.Exception is { } ex)
        {
            row["exceptionType"] = ex.GetType().Name;
            row["hresult"] = ex.HResult;
        }
        return row;
    }
}
