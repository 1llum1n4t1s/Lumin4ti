using System.Globalization;
using System.Text.RegularExpressions;

namespace Lumin4ti.Core.Services;

/// <summary>
/// 外部コマンドの進捗行を、画面に出す直近の数行へまとめる。
/// DISM の進捗バー (<c>[====97.6%====]</c>) は <c>\r</c> で同じ行を書き直すため、通知のたびに積むと
/// 同じバーで欄が埋まり、手順の行や経過時間が押し出される。バーは「現在の割合」、
/// <see cref="ProcessCommandExecutor.FormatHeartbeat"/> の経過時間は「最新の経過」の 1 か所だけを上書きし、
/// それ以外の行は直前と同じものを捨てて最大 <c>capacity</c> 行を保つ。
/// 通知は別スレッドから届くことがあるため、操作はすべてロックの中で行う。
/// </summary>
public sealed partial class ProgressLineBuffer
{
    private const string StatusSeparator = " · ";

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Queue<string> _lines;
    private double? _percent;
    private string? _heartbeat;

    public ProgressLineBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _capacity = capacity;
        _lines = new Queue<string>(capacity + 1);
    }

    /// <summary>現在の割合 (進捗バーが届いていなければ null)。</summary>
    public double? Percent
    {
        get
        {
            lock (_gate)
            {
                return _percent;
            }
        }
    }

    /// <summary>1 行を取り込む。空白だけの行は捨てる。通常の行は行頭の字下げを残し、行末の空白だけを除く。</summary>
    public void Add(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        var text = line.TrimEnd();
        lock (_gate)
        {
            if (TryParseProgressBar(text, out var percent))
            {
                _percent = percent;
            }
            else if (ProcessCommandExecutor.IsHeartbeatLine(text))
            {
                _heartbeat = text.Trim();
            }
            else if (_lines.Count == 0 || _lines.Last() != text)
            {
                // 新しい手順の行が来たら、前のコマンドの割合と経過は古いので消す。
                _percent = null;
                _heartbeat = null;
                _lines.Enqueue(text);
                while (_lines.Count > _capacity)
                {
                    _lines.Dequeue();
                }
            }
        }
    }

    /// <summary>すべての行・割合・経過を消す (操作の開始時に呼ぶ)。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _lines.Clear();
            _percent = null;
            _heartbeat = null;
        }
    }

    /// <summary>通常の行に、割合と経過をまとめた 1 行を末尾へ足した表示用の文字列。</summary>
    public string Render()
    {
        lock (_gate)
        {
            var lines = new List<string>(_lines);
            var status = string.Join(StatusSeparator, new[]
            {
                _percent is { } p ? p.ToString("0.0", CultureInfo.InvariantCulture) + "%" : null,
                _heartbeat,
            }.Where(part => !string.IsNullOrEmpty(part)));
            if (status.Length > 0)
            {
                lines.Add(status);
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    /// <summary>DISM の進捗バーの行なら、その割合を返す。割合の無い角括弧の行はバーとしない。</summary>
    public static bool TryParseProgressBar(string line, out double percent)
    {
        ArgumentNullException.ThrowIfNull(line);
        var match = ProgressBarPattern().Match(line.Trim());
        if (match.Success
            && double.TryParse(match.Groups[1].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out percent))
        {
            return true;
        }

        percent = 0;
        return false;
    }

    [GeneratedRegex(@"^\[[=\s]*(\d{1,3}(?:\.\d+)?)%[=\s]*\]$", RegexOptions.CultureInvariant)]
    private static partial Regex ProgressBarPattern();
}
