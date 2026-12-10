using System;
using System.IO;
using System.Text;

namespace RaGUI.Core.Run;

/// <summary>Incrementally reads a UTF-16 (/UNILOG) log file that robocopy is still writing.</summary>
public sealed class LogTailer
{
    private readonly string _path;
    private readonly Decoder _decoder = new UnicodeEncoding(false, true).GetDecoder();
    private readonly StringBuilder _partial = new();
    private readonly byte[] _buf = new byte[64 * 1024];
    private readonly char[] _chars = new char[64 * 1024];
    private long _pos;
    private bool _bomChecked;

    public LogTailer(string path) => _path = path;

    public long BytesRead => _pos;

    /// <summary>Reads what's new and calls <paramref name="onLine"/> for each complete line.</summary>
    public void Poll(Action<string> onLine, bool final = false)
    {
        if (!File.Exists(_path)) return;
        using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < _pos) { _pos = 0; _bomChecked = false; _partial.Clear(); } // file was replaced
            fs.Position = _pos;
            int n;
            while ((n = fs.Read(_buf, 0, _buf.Length)) > 0)
            {
                int offset = 0;
                if (!_bomChecked && _pos == 0 && n >= 2)
                {
                    if (_buf[0] == 0xFF && _buf[1] == 0xFE) offset = 2;
                    _bomChecked = true;
                }
                _pos += n;
                int c = _decoder.GetChars(_buf, offset, n - offset, _chars, 0);
                Emit(_chars, c, onLine);
            }
        }
        if (final && _partial.Length > 0)
        {
            onLine(_partial.ToString().TrimEnd('\r'));
            _partial.Clear();
        }
    }

    private void Emit(char[] chars, int count, Action<string> onLine)
    {
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            if (chars[i] != '\n') continue;
            _partial.Append(chars, start, i - start);
            var line = _partial.ToString();
            if (line.EndsWith("\r", StringComparison.Ordinal)) line = line.Substring(0, line.Length - 1);
            onLine(line);
            _partial.Clear();
            start = i + 1;
        }
        if (start < count) _partial.Append(chars, start, count - start);
    }
}
