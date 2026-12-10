using System.Buffers;
using System.Text.Json;

namespace KinahLedger.Ui;

/// <summary>
/// Whether a value's JSON differs from the last one asked about, without the JSON ever being a string: it is written into
/// one of two reused byte buffers and compared with the other. The same answer as comparing JsonSerializer.Serialize strings
/// (the same serializer and options, UTF-8 instead of UTF-16). The Events cards' redraw check compared the runs' JSON as a
/// string every half second, two copies of up to half a megabyte each tick (~0.9 MB/s of garbage, 2026-12-10).
/// </summary>
internal sealed class JsonChange
{
    ArrayBufferWriter<byte> _last = new(), _next = new();
    Utf8JsonWriter? _writer;
    bool _any;

    /// <summary>True when <paramref name="value"/> as JSON is not what it was at the last call (true the first time).</summary>
    public bool Changed<T>(T value)
    {
        _next.ResetWrittenCount();
        if (_writer == null) _writer = new Utf8JsonWriter(_next); else _writer.Reset(_next);
        JsonSerializer.Serialize(_writer, value);
        _writer.Flush();
        bool same = _any && _last.WrittenSpan.SequenceEqual(_next.WrittenSpan);
        (_last, _next) = (_next, _last);
        _any = true;
        return !same;
    }

    /// <summary>Forget the last value: the next call says changed.</summary>
    public void Forget() => _any = false;
}
