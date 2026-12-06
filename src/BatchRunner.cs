using System.Diagnostics;
using System.IO;
using System.Text;

namespace HotaruCodeViz;

/// <summary>まとめ実行 1 回がどう終わったか。</summary>
public enum BatchEnd
{
    /// <summary>最後まで走った。</summary>
    Finished,

    /// <summary>ステップ数の上限を超えたので打ち切った。</summary>
    StepLimit,

    /// <summary>停止ボタンで、実行の途中で止めた。</summary>
    Stopped,

    /// <summary>始める前に停止ボタンが押されていたので、走らせなかった（結果として記録しない）。</summary>
    Cancelled,

    /// <summary>ユーザーのプログラムが例外を投げた。</summary>
    Failed,
}

/// <param name="Steps">実行したステップ数（上限で打ち切ったときは上限）</param>
/// <param name="AllocatedBytes">ユーザーのプログラムが割り当てたメモリ（最後まで走ったときだけ。それ以外は -1）</param>
/// <param name="Error">Failed のときの例外</param>
public sealed record BatchOutcome(BatchEnd End, long Steps, double Seconds, long AllocatedBytes, Exception? Error)
{
    /// <summary>例外の短い説明（「IndexOutOfRangeException: …」）。</summary>
    public string? ErrorText => Error is null ? null : $"{Error.GetType().Name}: {Error.Message}";
}

/// <summary>
/// 画面を更新せずに全速で 1 回実行する（🧪 テスト・計算量の測定・⚖ 比較・🏁 アルゴリズム比較で共通）。
/// ユーザーコードのスレッドから呼ぶ。Tracer は 1 つしかないので、同時に 2 つは走らせられない。
/// </summary>
public static class BatchRunner
{
    /// <param name="output">Console 出力の行き先</param>
    /// <param name="cancelled">停止ボタンが押されたか。Tracer.Reset が停止の合図も消すので、Reset のあとにもう一度見る</param>
    /// <param name="configure">Reset のあと、実行の前に Tracer を設定する（Counts・OnVars など）</param>
    public static BatchOutcome Run(BuildResult build, string input, TextWriter output, long maxSteps, Func<bool> cancelled,
        Action? configure = null)
    {
        Tracer.Reset();
        // これより後に押された停止は、Tracer に合図が残る
        if (cancelled()) return new BatchOutcome(BatchEnd.Cancelled, 0, 0, -1, null);
        Tracer.FastForward = true;
        Tracer.MaxSteps = maxSteps;
        configure?.Invoke();
        var prevIn = Console.In;
        var prevOut = Console.Out;
        Console.SetIn(new StringReader(input));
        Console.SetOut(output);

        var end = BatchEnd.Finished;
        long allocated = -1;
        Exception? error = null;
        var sw = Stopwatch.StartNew();
        try
        {
            allocated = CodeRunner.Execute(build.Bytes!, build.ReferenceFiles);
        }
        catch (StepLimitExceededException)
        {
            end = BatchEnd.StepLimit;
        }
        catch (ExecutionStoppedException)
        {
            end = BatchEnd.Stopped;
        }
        catch (Exception ex)
        {
            end = BatchEnd.Failed;
            error = ex;
        }
        finally
        {
            Console.SetIn(prevIn);
            Console.SetOut(prevOut);
        }
        var seconds = sw.Elapsed.TotalSeconds;
        // 上限を超えた 1 歩目で止まるので、上限にそろえる
        long steps = Math.Min(Tracer.StepCount, maxSteps);
        return new BatchOutcome(end, steps, seconds, allocated, error);
    }
}

/// <summary>出力の先頭だけを取っておく Writer（まとめ実行中は出力を画面に流さない）。</summary>
public sealed class LimitedWriter(int limit) : TextWriter
{
    private readonly StringBuilder _sb = new();

    public override Encoding Encoding => Encoding.UTF8;

    /// <summary>上限を超えて、捨てた文字がある。</summary>
    public bool Truncated { get; private set; }

    public override void Write(char value)
    {
        if (_sb.Length < limit) _sb.Append(value);
        else Truncated = true;
    }

    public override void Write(string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        int room = limit - _sb.Length;
        if (value.Length > room) Truncated = true;
        if (room > 0) _sb.Append(value.AsSpan(0, Math.Min(value.Length, room)));
    }

    public override string ToString() => _sb.ToString();
}
