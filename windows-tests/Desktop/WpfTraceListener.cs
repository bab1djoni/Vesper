using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

namespace Vesper.DesktopSmoke;

/// <summary>Collects WPF PresentationTraceSources messages (binding errors, markup/resource warnings).</summary>
internal sealed class WpfTraceListener : TraceListener
{
    private readonly string _source;
    private readonly List<string> _sink;
    private readonly object _gate;
    private readonly StringBuilder _pending = new();

    public WpfTraceListener(string source, List<string> sink, object gate)
    {
        _source = source;
        _sink = sink;
        _gate = gate;
    }

    public override void Write(string? message)
    {
        if (string.IsNullOrEmpty(message))
            return;

        lock (_gate)
        {
            _pending.Append(message);
        }
    }

    public override void WriteLine(string? message)
    {
        string text;
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(message))
                _pending.Append(message);
            text = _pending.ToString().Trim();
            _pending.Clear();
            if (text.Length == 0)
                return;
            if (text.Length > 1500)
                text = text[..1500] + "...";
            if (_sink.Count < 400)
                _sink.Add($"[{_source}] {text}");
        }
    }
}
