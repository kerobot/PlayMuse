using NAudio.Wave;
using PlayMuse.Core.Services;
using System.Linq;

namespace PlayMuse.Tests.Services;

public class SpectrumAnalyzerServiceTests
{
    private const int SampleRate = 44100;
    private const int FftLength2048 = 2048;

    private static byte[] BuildToneSamples(int frameCount, int channels)
    {
        // 単純な正弦波に近い値を用いて、FFT解析後に非無音のバンドレベルが得られるようにする。
        var buffer = new byte[frameCount * channels * sizeof(short)];
        for (var frame = 0; frame < frameCount; frame++)
        {
            var value = (short)(short.MaxValue * Math.Sin(2 * Math.PI * frame / 32.0));
            for (var ch = 0; ch < channels; ch++)
            {
                var offset = (frame * channels + ch) * sizeof(short);
                BitConverter.GetBytes(value).CopyTo(buffer, offset);
            }
        }

        return buffer;
    }

    [Fact]
    public void GetBandLevels_WithCoarseCallbackInterval_DoesNotTimeoutPrematurely()
    {
        // 排他モードのように PushSamples の呼び出し間隔が粗い(約200ms)場合でも、
        // 固定150msタイムアウトで誤って無音判定されないことを確認する。
        var service = new SpectrumAnalyzerService();
        var format = new WaveFormat(SampleRate, 16, 2);
        var buffer = BuildToneSamples(FftLength2048, 2);

        service.PushSamples(buffer, format);
        Thread.Sleep(200);
        service.PushSamples(buffer, format);
        Thread.Sleep(200);
        service.PushSamples(buffer, format);

        var levels = service.GetBandLevels();

        Assert.Contains(levels, band => band.Level > 0);
    }

    [Fact]
    public void GetBandLevels_AfterSilenceTimeout_ReturnsZeroLevels()
    {
        var service = new SpectrumAnalyzerService();
        var format = new WaveFormat(SampleRate, 16, 2);
        var buffer = BuildToneSamples(FftLength2048, 2);

        service.PushSamples(buffer, format);
        var beforeTimeout = service.GetBandLevels();
        Assert.Contains(beforeTimeout, band => band.Level > 0);

        // 無音タイムアウト(最小150ms)を超えるまで待機し、再生停止とみなされることを確認する。
        Thread.Sleep(250);

        IReadOnlyList<SpectrumBandLevel> afterTimeout = beforeTimeout;
        for (var i = 0; i < 50; i++)
        {
            afterTimeout = service.GetBandLevels();
        }

        Assert.All(afterTimeout, band => Assert.Equal(0, band.Level));
    }
    [Fact]
    public void GetBandLevels_WithLongExclusiveStyleBuffer_AppliesMultipleSubChunkSteps()
    {
        // 排他モードのように1回のPushSamplesが約300ms分(10msサブチャンク30個分)を一括で含む場合でも、
        // サブチャンク到着数ぶんの平滑化ステップが適用され、1回分のみ適用した場合よりも
        // 目標レベルへ近づくことを確認する。
        var format = new WaveFormat(SampleRate, 16, 2);

        var singleStepService = new SpectrumAnalyzerService();
        var shortBuffer = BuildToneSamples(FftLength2048, 2);
        singleStepService.PushSamples(shortBuffer, format);
        var singleStepLevels = singleStepService.GetBandLevels();

        var multiStepService = new SpectrumAnalyzerService();
        var longFrameCount = (int)(SampleRate * 0.3);
        var longBuffer = BuildToneSamples(longFrameCount, 2);
        multiStepService.PushSamples(longBuffer, format);
        var multiStepLevels = multiStepService.GetBandLevels();

        var singleStepMax = singleStepLevels.Max(band => band.Level);
        var multiStepMax = multiStepLevels.Max(band => band.Level);

        Assert.True(multiStepMax > singleStepMax);
    }
}
