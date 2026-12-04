using NAudio.Wave;

namespace PlayMuse.Core.Services;

/// <summary>
/// 再生波形をキャプチャし、L/Rチャンネル別の縦型音量レベルメーター用レベル（0〜10、ピークホールド込み）を
/// 算出するサービス。スペクトラムアナライザーより高速に追従させるため、FFTを用いずピーク検出のみで動作する。
/// </summary>
public sealed class ChannelLevelMeterService : IChannelLevelMeterService
{
    private const double MinDecibel = -60.0;
    private const double MaxDecibel = 0.0;
    private const int LevelSteps = 10;

    /// <summary>レベルメーター用のアタック係数。スペクトラムより高速に追従させるため大きめの値にする。</summary>
    private const double LevelAttackFactor = 0.9;

    /// <summary>レベルメーター用のリリース係数。小さいほどゆっくり減衰し、点滅しにくくなる。</summary>
    private const double LevelReleaseFactor = 0.2;

    /// <summary>ピークホールドが1回の更新あたりに減衰する段数。</summary>
    private const double PeakDecayPerUpdate = 0.1;

    /// <summary>平滑化・ピークホールドの値が指数的減衰のため厳密な0に到達しないので、この値未満で0へスナップする。</summary>
    private const double LevelSnapToZeroThreshold = 0.05;

    /// <summary>平滑化・ピークホールドの値が指数的漸近のため厳密な最大値(LevelSteps)に到達しないので、
    /// この値未満の差であれば最大値へスナップする。これにより音量最大時に最上段が確実に点灯する。</summary>
    private const double LevelSnapToMaxThreshold = 0.05;

    /// <summary>再生停止とみなすまでの、最終サンプル受信からの猶予時間の下限値。
    /// WASAPI共有/排他モードでPushSamplesの実際のコールバック間隔が異なる（排他モードの方が粗くなりやすい）ため、
    /// 下限値はこの値としつつ、実測された平均プッシュ間隔に応じて<see cref="GetAdaptiveSilenceTimeoutMilliseconds"/>で動的に引き上げる。</summary>
    private const double MinSilenceTimeoutMilliseconds = 150.0;

    /// <summary>適応的な無音判定閾値の上限値。コールバック間隔が異常に開いた場合でも、無限に無音判定を先延ばししないための歯止め。</summary>
    private const double MaxSilenceTimeoutMilliseconds = 800.0;

    /// <summary>適応的な無音判定閾値を、実測平均プッシュ間隔の何倍に設定するか。</summary>
    private const double SilenceTimeoutIntervalMultiplier = 4.0;

    /// <summary>実測プッシュ間隔の指数移動平均を更新する係数（0〜1）。大きいほど直近の値に素早く追従する。</summary>
    private const double PushIntervalAverageFactor = 0.1;

    /// <summary>
    /// サブチャンク分割の時間幅(ミリ秒)。排他モードのように1回のPushSamplesが数十ms分を一括で届ける場合でも、
    /// 共有モードの実測間隔(約10ms)相当の粒度でピークを抽出し、表示の滑らかさを揃える。
    /// </summary>
    private const double SubChunkMilliseconds = 10.0;

    /// <summary>
    /// サブチャンクピークキューの最大保持件数。GetLevelsが呼ばれないまま長時間経過した場合にキューが
    /// 無限に肥大化したり、再生再開時に古いイベントが一気に消化されて不自然な急速遷移になるのを防ぐ。
    /// </summary>
    private const int MaxQueuedSubChunks = 50;

    private const long NoSampleReceivedTicks = -1;

    private const double FullScale8Bit = 128.0;
    private const double FullScale16Bit = 32768.0;
    private const double FullScale24Bit = 8388608.0;
    private const double FullScale32Bit = 2147483648.0;
    private const int Offset8Bit = 128;
    private const int SignBit24Bit = 0x800000;
    private const int SignExtensionMask24Bit = unchecked((int)0xFF000000);
    private const double DecibelScale = 20.0;

    private readonly Lock sync = new();

    private double leftSmoothedLevel;
    private double rightSmoothedLevel;
    private double leftPeakHoldLevel;
    private double rightPeakHoldLevel;
    private long lastSampleTicks = NoSampleReceivedTicks;
    private double averagePushIntervalMilliseconds;
    private readonly Queue<double> leftSubChunkPeaks = new();
    private readonly Queue<double> rightSubChunkPeaks = new();

    /// <summary>
    /// 再生波形のバイト列を受け取り、L/Rチャンネル（先頭2ch）のフレーム内最大振幅を求めて保持する。
    /// モノラル(1ch)の場合はL値をRにも複製する。
    /// </summary>
    public void PushSamples(ReadOnlySpan<byte> buffer, WaveFormat format)
    {
        if (buffer.IsEmpty)
        {
            return;
        }

        var channels = Math.Max(1, format.Channels);
        var bytesPerSample = format.BlockAlign > 0 && channels > 0
            ? format.BlockAlign / channels
            : format.BitsPerSample / 8;
        if (bytesPerSample <= 0)
        {
            return;
        }

        var frameSize = bytesPerSample * channels;
        if (frameSize <= 0)
        {
            return;
        }

        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat;
        var containerBits = bytesPerSample * 8;
        var frameCount = buffer.Length / frameSize;
        if (frameCount <= 0)
        {
            return;
        }

        // サブチャンク(約SubChunkMilliseconds分)ごとの最大振幅を求め、後でパイプライン式に
        // 段階的に消費できるようにする。排他モードでは1回の呼び出しが数十ms分を一括で含むため、
        // 全体の最大値のみではカクつきが目立つ。
        var subChunkFrameCount = Math.Max(1, (int)(format.SampleRate * SubChunkMilliseconds / 1000.0));
        var leftMax = 0.0;
        var rightMax = 0.0;

        for (var frame = 0; frame < frameCount; frame++)
        {
            var frameOffset = frame * frameSize;

            var leftOffset = frameOffset;
            var leftSample = Math.Abs(ReadSample(buffer.Slice(leftOffset, bytesPerSample), isFloat, containerBits));
            if (leftSample > leftMax)
            {
                leftMax = leftSample;
            }

            // モノラルはLをRへ複製、2chを超えるフォーマットはch1(R)のみを参照し、3ch目以降は無視する。
            var rightChannelIndex = channels > 1 ? 1 : 0;
            var rightOffset = frameOffset + rightChannelIndex * bytesPerSample;
            var rightSample = Math.Abs(ReadSample(buffer.Slice(rightOffset, bytesPerSample), isFloat, containerBits));
            if (rightSample > rightMax)
            {
                rightMax = rightSample;
            }

            var isLastFrame = frame == frameCount - 1;
            var isSubChunkBoundary = (frame + 1) % subChunkFrameCount == 0;
            if (isSubChunkBoundary || isLastFrame)
            {
                lock (sync)
                {
                    EnqueueSubChunkPeak(leftSubChunkPeaks, leftMax);
                    EnqueueSubChunkPeak(rightSubChunkPeaks, rightMax);
                }

                leftMax = 0.0;
                rightMax = 0.0;
            }
        }

        lock (sync)
        {
            var now = Environment.TickCount64;
            if (lastSampleTicks != NoSampleReceivedTicks)
            {
                var interval = (double)(now - lastSampleTicks);
                averagePushIntervalMilliseconds = averagePushIntervalMilliseconds <= 0.0
                    ? interval
                    : averagePushIntervalMilliseconds + (interval - averagePushIntervalMilliseconds) * PushIntervalAverageFactor;
            }

            lastSampleTicks = now;
        }
    }

    /// <summary>
    /// 直近のピーク振幅から表示レベル（0〜10、ピークホールド込み）を算出する。UI側のタイマーから定期的に呼び出される想定。
    /// </summary>
    public (ChannelLevel Left, ChannelLevel Right) GetLevels()
    {
        bool isSilentTimeout;
        double[] leftSteps;
        double[] rightSteps;

        lock (sync)
        {
            var silenceTimeoutMilliseconds = GetAdaptiveSilenceTimeoutMilliseconds();
            isSilentTimeout = lastSampleTicks == NoSampleReceivedTicks
                || Environment.TickCount64 - lastSampleTicks > silenceTimeoutMilliseconds;

            // キューに溜まっている全サブチャンクピークを取り出し、時系列順に複数ステップとして扱う。
            // これにより、排他モードのように1回のPushSamplesが数十ms分を一括で含む場合でも、
            // UI呼び出し毎に複数の時間ステップ分の追従/減衰を段階的に計算できる。
            leftSteps = DequeueAll(leftSubChunkPeaks);
            rightSteps = DequeueAll(rightSubChunkPeaks);
        }

        if (isSilentTimeout)
        {
            leftSteps = [0.0];
            rightSteps = [0.0];
        }
        else if (leftSteps.Length == 0)
        {
            // サブチャンクがまだ蓄積されていない(共有モード等で前回呼び出しから短時間しか経過していない)場合は、
            // 現在の表示値を維持するために現在の平滑化済みレベルを目標として渡す。
            leftSteps = [AmplitudeLevelFromSmoothed(leftSmoothedLevel)];
            rightSteps = [AmplitudeLevelFromSmoothed(rightSmoothedLevel)];
        }

        ChannelLevel left = default;
        ChannelLevel right = default;
        foreach (var step in leftSteps)
        {
            left = BuildLevel(step, ref leftSmoothedLevel, ref leftPeakHoldLevel);
        }

        foreach (var step in rightSteps)
        {
            right = BuildLevel(step, ref rightSmoothedLevel, ref rightPeakHoldLevel);
        }

        return (left, right);
    }

    /// <summary>平滑化済みレベル(0〜LevelSteps)を、そのまま目標値として使える形で返す。</summary>
    private static double AmplitudeLevelFromSmoothed(double smoothedLevel) => smoothedLevel;

    /// <summary>キュー内の全要素を振幅から表示レベルに変換した上で配列として取り出し、キューを空にする。</summary>
    private static double[] DequeueAll(Queue<double> queue)
    {
        if (queue.Count == 0)
        {
            return [];
        }

        var result = new double[queue.Count];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = AmplitudeToLevel(queue.Dequeue());
        }

        return result;
    }

    /// <summary>サブチャンクピークをキューに追加し、上限件数を超えた場合は最も古い要素を破棄する。
    /// 呼び出し側は必ず <see cref="sync"/> を保持した状態で呼ぶこと。</summary>
    private static void EnqueueSubChunkPeak(Queue<double> queue, double peak)
    {
        queue.Enqueue(peak);
        while (queue.Count > MaxQueuedSubChunks)
        {
            queue.Dequeue();
        }
    }

    /// <summary>
    /// 保持している振幅・平滑化レベル・ピークホールド状態をすべて初期化する。再生停止時やフォーマット変更時に呼ぶ。
    /// </summary>
    public void Reset()
    {
        lock (sync)
        {
            lastSampleTicks = NoSampleReceivedTicks;
            averagePushIntervalMilliseconds = 0.0;
            leftSubChunkPeaks.Clear();
            rightSubChunkPeaks.Clear();
        }

        leftSmoothedLevel = 0.0;
        rightSmoothedLevel = 0.0;
        leftPeakHoldLevel = 0.0;
        rightPeakHoldLevel = 0.0;
    }

    /// <summary>デバイス/共有・排他モードによって異なるPushSamplesの実測間隔に応じ、
    /// 無音判定閾値を動的に引き上げる。実測間隔が薄い（未受信）間は最小値を返す。
    /// 呼び出し側は必ず <see cref="sync"/> を保持した状態で呼ぶこと。</summary>
    private double GetAdaptiveSilenceTimeoutMilliseconds()
    {
        if (averagePushIntervalMilliseconds <= 0.0)
        {
            return MinSilenceTimeoutMilliseconds;
        }

        var adaptive = averagePushIntervalMilliseconds * SilenceTimeoutIntervalMultiplier;
        return Math.Clamp(adaptive, MinSilenceTimeoutMilliseconds, MaxSilenceTimeoutMilliseconds);
    }

    /// <summary>振幅の絶対値(0.0〜1.0)をデシベル経由で0〜<see cref="LevelSteps"/>の目標レベルへ変換する。</summary>
    private static double AmplitudeToLevel(double amplitude)
    {
        var decibel = amplitude <= 0 ? MinDecibel : DecibelScale * Math.Log10(amplitude);
        var clamped = Math.Clamp(decibel, MinDecibel, MaxDecibel);
        var normalized = (clamped - MinDecibel) / (MaxDecibel - MinDecibel);
        return normalized * LevelSteps;
    }

    private static ChannelLevel BuildLevel(double target, ref double smoothedLevel, ref double peakHoldLevel)
    {
        var factor = target > smoothedLevel ? LevelAttackFactor : LevelReleaseFactor;
        smoothedLevel += (target - smoothedLevel) * factor;
        if (smoothedLevel < LevelSnapToZeroThreshold)
        {
            smoothedLevel = 0.0;
        }
        else if (LevelSteps - smoothedLevel < LevelSnapToMaxThreshold)
        {
            smoothedLevel = LevelSteps;
        }

        if (smoothedLevel >= peakHoldLevel)
        {
            peakHoldLevel = smoothedLevel;
        }
        else
        {
            peakHoldLevel = Math.Max(smoothedLevel, peakHoldLevel - PeakDecayPerUpdate);
            if (peakHoldLevel < LevelSnapToZeroThreshold)
            {
                peakHoldLevel = 0.0;
            }
        }

        return new ChannelLevel(smoothedLevel, peakHoldLevel);
    }

    private static double ReadSample(ReadOnlySpan<byte> sampleBytes, bool isFloat, int bitsPerSample)
    {
        if (isFloat && bitsPerSample == 32)
        {
            return BitConverter.ToSingle(sampleBytes);
        }

        return bitsPerSample switch
        {
            16 => BitConverter.ToInt16(sampleBytes) / FullScale16Bit,
            24 => Read24BitSample(sampleBytes) / FullScale24Bit,
            32 => BitConverter.ToInt32(sampleBytes) / FullScale32Bit,
            8 => (sampleBytes[0] - Offset8Bit) / FullScale8Bit,
            _ => 0.0,
        };
    }

    private static int Read24BitSample(ReadOnlySpan<byte> sampleBytes)
    {
        var value = sampleBytes[0] | (sampleBytes[1] << 8) | (sampleBytes[2] << 16);
        if ((value & SignBit24Bit) != 0)
        {
            value |= SignExtensionMask24Bit;
        }

        return value;
    }
}
