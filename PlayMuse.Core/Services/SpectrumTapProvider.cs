using Microsoft.Extensions.Logging;
using NAudio.Wave;

namespace PlayMuse.Core.Services;

/// <summary>
/// リサンプル後・WasapiPlayer初期化前の位置に挟み込み、再生データを透過的にそのまま出力しつつ
/// <see cref="ISpectrumAnalyzerService"/> へキャプチャさせるパススルー <see cref="IWaveProvider"/>。
/// </summary>
internal sealed class SpectrumTapProvider(
    IWaveProvider source,
    ISpectrumAnalyzerService spectrumAnalyzer,
    IChannelLevelMeterService channelLevelMeter,
    ILogger? logger = null,
    string? diagnosticsLabel = null) : IWaveProvider
{
    /// <summary>
    /// 診断用の<c>Read()</c>呼び出し間隔・バッファサイズ統計を集計してログ出力する周期（ミリ秒）。
    /// 共有/排他モードでのコールバック挙動の違いを調査するための一時計測用。
    /// </summary>
    private const int DiagnosticsFlushIntervalMilliseconds = 2000;

    private readonly object diagnosticsGate = new();
    private long lastReadTicks = -1;
    private long intervalCount;
    private double intervalSumMilliseconds;
    private double intervalMinMilliseconds = double.MaxValue;
    private double intervalMaxMilliseconds;
    private long bytesSum;
    private int bytesMin = int.MaxValue;
    private int bytesMax;
    private long lastFlushTicks = Environment.TickCount64;

    public WaveFormat WaveFormat => source.WaveFormat;

    public int Read(Span<byte> buffer)
    {
        var bytesRead = source.Read(buffer);

        if (bytesRead > 0)
        {
            spectrumAnalyzer.PushSamples(buffer[..bytesRead], WaveFormat);
            channelLevelMeter.PushSamples(buffer[..bytesRead], WaveFormat);
            RecordDiagnostics(bytesRead);
        }

        return bytesRead;
    }

    /// <summary>
    /// 排他モードでのレベルメーター/スペクトラムアナライザ振幅異常調査のための一時計測。
    /// <c>Read()</c>呼び出し間隔とバッファサイズの分布（最小/最大/平均）を一定周期でDebugログ出力する。
    /// </summary>
    private void RecordDiagnostics(int bytesRead)
    {
        if (logger is null || !logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        var now = Environment.TickCount64;

        lock (diagnosticsGate)
        {
            if (lastReadTicks >= 0)
            {
                var intervalMilliseconds = (double)(now - lastReadTicks);
                intervalCount++;
                intervalSumMilliseconds += intervalMilliseconds;
                intervalMinMilliseconds = Math.Min(intervalMinMilliseconds, intervalMilliseconds);
                intervalMaxMilliseconds = Math.Max(intervalMaxMilliseconds, intervalMilliseconds);
            }

            lastReadTicks = now;

            bytesSum += bytesRead;
            bytesMin = Math.Min(bytesMin, bytesRead);
            bytesMax = Math.Max(bytesMax, bytesRead);

            if (now - lastFlushTicks < DiagnosticsFlushIntervalMilliseconds || intervalCount == 0)
            {
                return;
            }

            var avgIntervalMilliseconds = intervalSumMilliseconds / intervalCount;
            var avgBytes = bytesSum / (intervalCount + 1);

            logger.LogDebug(
                "SpectrumTapProvider[{Label}]: Read間隔(ms) min={IntervalMin:F2} max={IntervalMax:F2} avg={IntervalAvg:F2} / バッファサイズ(byte) min={BytesMin} max={BytesMax} avg={BytesAvg} (サンプル数={Count})",
                diagnosticsLabel ?? "unknown",
                intervalMinMilliseconds,
                intervalMaxMilliseconds,
                avgIntervalMilliseconds,
                bytesMin,
                bytesMax,
                avgBytes,
                intervalCount);

            intervalCount = 0;
            intervalSumMilliseconds = 0;
            intervalMinMilliseconds = double.MaxValue;
            intervalMaxMilliseconds = 0;
            bytesSum = 0;
            bytesMin = int.MaxValue;
            bytesMax = 0;
            lastFlushTicks = now;
        }
    }
}
