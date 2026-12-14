using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using Serilog.Core;
using Serilog.Events;

namespace TunnelSwitch.App.Hosting;

/// <summary>The last few hundred log lines, for the Details panel.</summary>
public sealed class LogBuffer : ILogEventSink
{
    private const int Capacity = 300;
    private readonly ObservableCollection<string> _lines = [];
    private readonly Dispatcher _dispatcher;

    public LogBuffer(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        Lines = new ReadOnlyObservableCollection<string>(_lines);
    }

    public ReadOnlyObservableCollection<string> Lines { get; }

    public ActivityTimeline Timeline { get; } = new();

    public void Emit(LogEvent logEvent)
    {
        var level = logEvent.Level switch
        {
            LogEventLevel.Warning => "WRN",
            LogEventLevel.Error or LogEventLevel.Fatal => "ERR",
            LogEventLevel.Debug or LogEventLevel.Verbose => "DBG",
            _ => "INF",
        };
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{logEvent.Timestamp.ToLocalTime():HH:mm:ss.fff} {level} {logEvent.RenderMessage(CultureInfo.InvariantCulture)}");
        if (logEvent.Exception is { } ex)
        {
            line += $" ({ex.GetType().Name}: {ex.Message})";
        }

        _dispatcher.BeginInvoke(() =>
        {
            _lines.Add(line);
            while (_lines.Count > Capacity)
            {
                _lines.RemoveAt(0);
            }
        });
    }
}
