using System.IO;
using System.Text;

namespace HotaruCodeViz;

// Console 出力：ユーザーのプログラムの出力をためて、UI のタイマーでまとめて書き出す
public partial class MainWindow
{
    // ================= Console 出力（まとめて書き出す） =================

    private void AppendOutput(string text)
    {
        OutputBox.AppendText(text);
        OutputBox.ScrollToEnd();
    }

    private void FlushOutput()
    {
        var text = _writer?.Drain();
        if (!string.IsNullOrEmpty(text)) AppendOutput(text);
    }

    private sealed class UiWriter : TextWriter
    {
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (_buffer) _buffer.Append(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            lock (_buffer) _buffer.Append(buffer, index, count);
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            lock (_buffer) _buffer.Append(value);
        }

        public string Drain()
        {
            lock (_buffer)
            {
                var s = _buffer.ToString();
                _buffer.Clear();
                return s;
            }
        }
    }
}
