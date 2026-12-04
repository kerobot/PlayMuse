## はじめに

以前「[WASAPI 排他モードでビットパーフェクト再生する音楽プレーヤーを WPF で作ってみた](https://zenn.dev/kerobot/articles/90190d8d203740)」という記事で、自作の音楽プレーヤー PlayMuse を紹介しました。

https://zenn.dev/kerobot/articles/90190d8d203740

その後、NAudio を 3.3 系にバージョンアップした話も書きました。

https://zenn.dev/kerobot/articles/3dbea3af69a50e

PlayMuse はビットパーフェクト再生のために WASAPI 排他モードで出力デバイスを専有してしまうのですが、そうすると困ったことが起きます。以前作った「時計・天気予報・音量メーター・スペクトラムアナライザ表示アプリ」WeatherWiser（今回 MuseWiser へ改名） が、出力デバイスをキャプチャできなくなってしまうのです。

今回は、この「排他モード中は見た目のメーターが死んでしまう」問題を、プロセス間通信（Named Pipe）で解決したので、対応の過程で踏んだいくつかの不具合や設計判断も含めて紹介します。

WeatherWiser はもともと音量メーターとスペクトラムアナライザも表示できていたのですが、今回あらためて PlayMuse と連携させることを目的に、それらの機能をベースに MuseWiser として全く新しく作り直すことにしました。

見た目も以前よりオシャレ（当社比）にしています。今回は、その作り直しのところと、その上で「排他モード中は見た目のメーターが死んでしまう」問題を、プロセス間通信（Named Pipe）で解決したところの両方を、対応の過程で踏んだいくつかの不具合や設計判断も含めて紹介します。

## 作ったもの

https://github.com/kerobot/PlayMuse

## WeatherWiser から MuseWiser への作り直し

MuseWiser は、もともと時計・天気予報・音量メーター・スペクトラムアナライザを表示していたデスクトップウィジェット「WeatherWiser」が実装していた機能をベースにしつつ PlayMuse と連携できるように新しく作り直したものです。

表示している情報の自体は大きくは変わっていませんが、「PlayMuse の再生状況と確実に連携できるウィジェット」として作り直すにあたり、実装や設定の持ち方だけでなく見た目も以前よりかっこよく（当社比）作り直しました。

デスクトップウィジェットなので、以下のような一般的なアプリとは違う作り込みが必要になります。

- ウィンドウ枠やタイトルバーを消し、背景を透過させた「貼り付いている感」の見た目にする（`WindowStyle="None"` + `AllowsTransparency="True"` + `Background="Transparent"`）
- タスクバーに表示させず、常に最前面（またはデスクトップに張り付くように最背面）に表示する
- ウィンドウの上でクリックしても、裏にあるデスクトップアイコンやウィンドウの操作を妨げないようにする（クリックスルー）
- マルチモニター環境を考慮し、どのモニターのどの位置に表示するかを設定できるようにする

クリックスルーは、WPF 標準の仕組みだけでは実現できないため、Win32 API の `GetWindowLong` / `SetWindowLong` を P/Invoke で呼び出し、拡張ウィンドウスタイルに `WS_EX_TRANSPARENT` を立てる方式にしました。

```csharp
/// <summary>
/// マウスメッセージを透過させる（クリックスルー）ウィンドウ拡張スタイル。
/// </summary>
private const int WS_EX_TRANSPARENT = 0x00000020;

/// <summary>
/// レイヤードウィンドウとして扱うための拡張スタイル（WS_EX_TRANSPARENT と併用する必要がある）。
/// </summary>
private const int WS_EX_LAYERED = 0x00080000;
```

`WeatherWiser` の時代は ViewModel があまり分割されていなかったのですが、作り直しにあたって MuseWiser では ViewModel を機能ごとに分割し、`MainViewModel` がそれぞれを束ねる形に整理しました。

```csharp
public sealed class MainViewModel : ViewModelBase, IAsyncDisposable
{
    public ClockViewModel Clock { get; }
    public WeatherViewModel Weather { get; }
    public VolumeMeterViewModel VolumeMeter { get; }
    public AudioDeviceInfoViewModel AudioDevice { get; }

    public MainViewModel(ClockViewModel clock, WeatherViewModel weather, VolumeMeterViewModel volumeMeter, AudioDeviceInfoViewModel audioDevice)
    {
        Clock = clock;
        Weather = weather;
        VolumeMeter = volumeMeter;
        AudioDevice = audioDevice;
        Weather.Start();
        VolumeMeter.Start();
    }
}
```

`VolumeMeterViewModel` と `AudioDeviceInfoViewModel` は、WeatherWiser 時代からあった音量メーター・スペクトラムアナライザ表示を、MuseWiser では改めて責務ごとの ViewModel として作り直したものです。この整理をしておいたことで、この後の「PlayMuse との Named Pipe 連携」を `AudioDeviceInfoViewModel` 側だけで完結させることができました。

表示内容は L/R レベルメーターと 16 バンドのスペクトラムアナライザですが、パネルのデザインも以前よ洗練したものとしています。

## 困っていたこと

MuseWiser は WASAPI ループバックキャプチャで既定の出力デバイスの音を拾い、レベルメーターとスペクトラムアナライザを描画する仕組みにしていました。

ところが、PlayMuse が WASAPI 排他モードでデバイスを握ってしまうと、OS のミキサーを経由しないため、ループバックキャプチャ側からは音がまったく拾えなくなります。排他モードはビットパーフェクト再生のために必要な仕組みなので、これは仕様上どうしようもありません。

そこで考えたのが、「PlayMuse が排他モードで再生している間は、PlayMuse 自身がレベル・スペクトラムの計算結果をプロセス間通信で MuseWiser に直接渡してしまおう」というアプローチです。共有モードに戻ったときは、今まで通り MuseWiser 側の WASAPI ループバックキャプチャに任せます。

## 全体の仕組み

```
PlayMuse (排他モードで再生中)
  └─ NamedPipeLevelMeterBroadcastService
    ・排他モードに入ったときだけ Named Pipe サーバーを起動
    ・33ms 周期（≒30fps、スペクトラムアナライザ表示に合わせた間隔）でレベル・スペクトラムを送信
    ・接続時にはデバイス名・サンプルレート・チャンネル数も送る
          │
          │ Named Pipe "PlayMuse.LevelMeter"
          ▼
MuseWiser
  └─ AdaptiveAudioCaptureService
    ・パイプ経由のキャプチャサービスと WASAPI ループバックキャプチャサービスを両方常時起動しておき、
      パイプの接続状態に応じて「採用するデータの出どころ」だけを切り替える
```

ポイントは、MuseWiser 側で「パイプが使えるときはパイプ、使えないときは WASAPI ループバック」という**自動フォールバック**を、`IAudioCaptureService` という共通インターフェースの裏側で実現しているところです。ViewModel 側はこの切り替えをまったく意識する必要がありません。

```csharp
public interface IAudioCaptureService : IDisposable
{
    event EventHandler<AudioCaptureDataEventArgs>? DataAvailable;
    event EventHandler<AudioCaptureDeviceInfo>? DeviceChanged;
    event EventHandler<AudioCaptureConnectionState>? ConnectionStateChanged;

    void Start();
    void Stop();
}
```

`AdaptiveAudioCaptureService` は、この `IAudioCaptureService` を実装する2つの具体クラス（パイプ経由とループバック）を内部に持ち、自身も同じインターフェースとして外部に振る舞います。

## Named Pipe でのメッセージのやり取り

パイプでやり取りするメッセージは、`PlayMuse.LevelMeterIpc` という共有ライブラリに切り出しました。フォーマットはシンプルに、「種別（1バイト）＋ペイロード長（4バイト）＋ペイロード」という固定ヘッダー形式にしています。

```csharp
internal enum LevelMeterMessageType : byte
{
    DeviceInfo = 0,
    Frame = 1,
}
```

1メッセージを必ず1回の `WriteAsync` で書き込むようにして、複数スレッドから同時に書き込まれてもメッセージ単位でのアトミック性が崩れないようにしています。受信側は `ReadExactlyAsync` でヘッダー分・ペイロード分を必ず読み切るまで待ち、途中でストリームが終わってしまったら `EndOfStreamException` を投げて「切断された」とみなす設計です。

```csharp
private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
{
    var totalRead = 0;
    while (totalRead < buffer.Length)
    {
        var read = await stream.ReadAsync(buffer.AsMemory(totalRead), cancellationToken).ConfigureAwait(false);
        if (read == 0)
        {
            throw new EndOfStreamException("パイプ接続が切断されました。");
        }

        totalRead += read;
    }
}
```

ちなみに、デバッグ実行中にこの `EndOfStreamException` が Visual Studio の「例外がスローされました」通知で何度も表示されることがありますが、これは非同期の await 継続ポイントごとに first-chance 例外の通知が複数回飛んでくるためで、実際の例外送出は1回だけです。最初は「大量に例外が出ている…？」と焦りましたが、ちゃんと catch されていて実害はありませんでした。

## つまずいたところ①：共有 → 排他 → 共有 の切り替えで復帰しない

最初に実装したときは、共有モードから排他モードに切り替わり、また共有モードに戻ったときに、MuseWiser 側のレベルメーターが固まったまま動かなくなる不具合がありました。

原因は、`WasapiRecorder` の `RecordingStopped` イベントをまったく監視しておらず、また、キャプチャ開始に失敗したときのリトライ処理も用意していなかったことです。一度キャプチャが止まってしまうと、何もトリガーがないまま復活できなかったわけです。

対応として、レコーダーに「世代番号」を持たせ、意図的に `Stop` したり出力デバイスが切り替わったりしたときは世代を進めて、古い世代からの `RecordingStopped` 通知は無視するようにしました。そのうえで、録音停止の検知時・開始失敗時のどちらでも、同じリトライ処理に合流させています。

```csharp
private void OnRecordingStopped(int generation, StoppedEventArgs args)
{
    lock (_gate)
    {
        if (!_started || generation != _recorderGeneration)
        {
            return;
        }

        _logger.LogInformation("ループバックキャプチャが停止しました（デバイス占有解放など）。再接続を試みます。");
        ScheduleRestartLocked();
    }
}
```

リトライ間隔は固定 1 秒にしました。最初は指数バックオフにして「失敗が続くほど待ち時間を延ばす」実装にしたのですが、そうすると共有モードに戻ったときの復帰がワンテンポ遅れてしまい、体感的な使い勝手が悪化したため、あっさり撤回して固定間隔に戻しています。ログの出力量と復帰の速さはトレードオフの関係にあり、今回は復帰の速さを優先しました。

## つまずいたところ②：排他モード中にエラーログが延々と流れ続ける

上記の対応で切り替え自体はスムーズになったのですが、実機で動かしてみると、排他モード中ずっと以下のようなログが 1 秒おきに流れ続けてしまいました。

```
例外がスローされました: 'NAudio.CoreAudioApi.AudioDeviceInUseException'
WasapiLoopbackAudioService: 既定の再生デバイスが排他モードで使用中のため、ループバックキャプチャを開始できません。解放され次第再試行します。
```

よく考えると当然で、`AdaptiveAudioCaptureService` はパイプ経由のキャプチャサービスと WASAPI ループバックキャプチャサービスを「両方とも常時起動」する設計にしていました。排他モード中はパイプ側のデータしか使わないのに、ループバック側は律儀に「デバイスが使えるようになるまで毎秒リトライ」を続けてしまっていたのです。パイプが生きている間は、そもそもループバック側の出番がないのだから、リトライする必要自体がありません。

そこで、ループバックキャプチャサービス側に `Suspend()` / `Resume()` を追加し、パイプが接続している間は明示的にループバック側のリトライを止めるようにしました。

```csharp
public void Suspend()
{
    lock (_gate)
    {
        if (_suspended)
        {
            return;
        }

        _suspended = true;
        _restartCts?.Cancel();
        _restartCts?.Dispose();
        _restartCts = null;

        StopCaptureLocked();
    }
}

public void Resume()
{
    lock (_gate)
    {
        if (!_suspended)
        {
            return;
        }

        _suspended = false;

        if (_started)
        {
            StartCaptureOnDefaultDevice();
        }
    }
}
```

これだけだと、保留中のリトライを1回止めるだけで終わってしまうので、キャプチャ開始につながる他の経路（デバイス変更の追従、リトライのスケジューリングと実行）にも、すべて `_suspended` のガードを入れています。

```csharp
private void ScheduleRestartLocked()
{
    if (!_started || _suspended)
    {
        return;
    }
    // ...リトライをスケジュール
}
```

あとは、呼び出し元の `AdaptiveAudioCaptureService` でパイプの接続状態が変わったタイミングでこれを呼び出すだけです。

```csharp
private void OnPipeConnectionStateChanged(object? sender, AudioCaptureConnectionState state)
{
    var isActive = state == AudioCaptureConnectionState.Connected;
    // ...（状態が変わらなければ何もしない）

    _isPipeActive = isActive;

    if (isActive)
    {
        // パイプが有効な間はループバックのリトライを止める
        _loopbackService.Suspend();
    }
    else
    {
        // パイプが切れたら即座に復帰を試みる
        _loopbackService.Resume();
    }
}
```

これで、排他モード中は不要なエラーログがぴたりと止まり、共有モードに戻った瞬間には `Resume()` によって即座にループバックキャプチャが再開されるようになりました。「止めるべきときにきちんと止める」というだけのことなのですが、両方のサービスを常時動かしておく設計にしていたぶん、後から気づきにくいポイントだったなと感じています。

新しくキャプチャ開始の経路を追加するときは、`_suspended` のガードを入れ忘れるとまたログが復活してしまうので、ここは今後の自分向けの注意メモでもあります。

## つまずいたところ③：排他モードだとレベルメーターとスペクトラムアナライザの振幅が激しくなる

パイプ経由の連携自体は安定して動くようになったのですが、実際に排他モードで再生しながら MuseWiser を眺めていると、共有モードのときに比べて音量レベルやスペクトラムアナライザの振幅が明らかに激しいことに気づきました。共有モードでは心地よい揺れ方で振幅していたのに、排他モードにするとレベルメーターがレベル3から最大レベルまで激しく上下動してしまう、という状態です。

まず疑ったのは PlayMuse 側（`SpectrumTapProvider` 経由で `ISpectrumAnalyzerService` / `IChannelLevelMeterService` にサンプルを渡している箇所）のコールバック間隔です。デバッグログで実測してみると、原因がはっきりしました。

```
共有モード: Read間隔(ms) min=9.00 max=12.00 avg=10.xx / バッファサイズ(byte) min=2880 max=2880
排他モード: Read間隔(ms) min=180.00 max=220.00 avg=200.xx / バッファサイズ(byte) min=57600 max=57600
```

共有モードでは約10ms・2880byte単位でコールバックが来るのに対し、排他モードでは約200ms・57600byte単位と、一度にまとめて大量のサンプルが渡ってきていたのです。WASAPI の `WithLatency` に排他モードでも共有モードと同じ200msを指定していたのが原因でした。

レベルメーターもスペクトラムアナライザも、内部的には「直近の振幅を目標値として、現在の表示レベルをアタック/リリース係数で少しずつ近づける」という一次遅れフィルタで平滑化しています。ところが、この平滑化処理は「1回のコールバックにつき1回」しか実行していなかったため、コールバック間隔が200msにもなる排他モードでは、更新頻度そのものが共有モードの1/20程度まで落ちてしまい、結果として大きな振幅の飛び（とそれに追従する分、さらに大きく動いているように見える）が発生していました。

加えて、このまとめ読みのために作っていた「無音判定用の固定150msタイムアウト」とも相性が悪く、200ms間隔のコールバックが固定タイムアウトをたびたび超えてしまい、無音と誤判定されてレベルがゼロ近くまで落ち込んでは、次のコールバックでまた一気に跳ね上がる、という挙動も重なっていました。

対応は大きく2段階に分けました。

一つ目は、WASAPI の排他モードレイテンシ自体を短縮することです。排他モード用に専用の定数を切り出し、30msに変更しました。

```csharp
private const int ExclusiveLatencyMilliseconds = 30;
private const int LatencyMilliseconds = 200;

// ...
var latency = isExclusive ? ExclusiveLatencyMilliseconds : LatencyMilliseconds;
```

これだけでも、実測のコールバック間隔が200ms前後から30ms前後まで短縮され、無音判定の誤発動はかなり収まりました。ただし、排他モードはハードウェアバッファの制約上、共有モードの10msまでは縮められず、依然として共有モードの約3倍の間隔（かつその分バッファサイズも大きい）でコールバックが来る状態でした。

そこで無音判定のほうも、固定タイムアウトではなく「実測した平均コールバック間隔に応じて動的に閾値を引き上げる」方式に変更しました。

```csharp
private double GetAdaptiveSilenceTimeoutMilliseconds()
{
    if (averagePushIntervalMilliseconds <= 0.0)
    {
        return MinSilenceTimeoutMilliseconds;
    }

    var adaptive = averagePushIntervalMilliseconds * SilenceTimeoutIntervalMultiplier;
    return Math.Clamp(adaptive, MinSilenceTimeoutMilliseconds, MaxSilenceTimeoutMilliseconds);
}
```

コールバック間隔そのものを指数移動平均で追跡しておき、その平均値の4倍（ただし150ms〜800msにクランプ）をタイムアウトとして使うようにしたことで、共有モードのような高頻度コールバックでは従来どおり素早く無音判定でき、排他モードのような粗いコールバックでも誤判定しなくなりました。

二つ目は、1回のコールバックに含まれる大量のサンプルを「約10msのサブチャンク」に分割し、その個数ぶんだけ平滑化処理を繰り返し適用するようにしたことです。レベルメーター側は、受信したバッファを10ms相当のフレーム数ごとに区切ってL/Rそれぞれのピーク値をキューに積んでおき、`GetLevels` が呼ばれたタイミングでキューに溜まっている分をまとめて順番に消費します。

```csharp
var subChunkFrameCount = Math.Max(1, (int)(format.SampleRate * SubChunkMilliseconds / 1000.0));
// ...フレームを走査しながら、サブチャンク境界ごとにピークをキューへ積む

// GetLevels 側
foreach (var step in leftSteps)
{
    left = BuildLevel(step, ref leftSmoothedLevel, ref leftPeakHoldLevel);
}
```

スペクトラムアナライザ側は、FFT自体を10msごとに何度も実行するのはコストが高いため、「直近のFFT結果を目標値として、到着したサブチャンク数ぶんだけ平滑化・ピークホールドの更新を繰り返す」という近似に割り切りました。

```csharp
private SpectrumBandLevel[] BuildLevels(double[] bandDecibels, int steps)
{
    // ...
    for (var step = 0; step < steps; step++)
    {
        var factor = target > smoothedLevels[b] ? LevelAttackFactor : LevelReleaseFactor;
        smoothedLevels[b] += (target - smoothedLevels[b]) * factor;
        // ...
    }
    // ピーク減衰量も steps 倍にして、見かけ上の更新頻度に合わせる
    peakLevels[b] = Math.Max(level, peakLevels[b] - PeakDecayPerUpdate * steps);
}
```

こうして「排他モードのレイテンシ短縮」「無音タイムアウトの動的化」「サブチャンク単位での複数ステップ平滑化」の3つを組み合わせたことで、排他モードでも共有モードとほぼ同等の滑らかさでレベルメーターとスペクトラムアナライザが表示されるようになりました。

振り返ってみると、最初から「コールバック間隔を実測する」ところから入ったのが結果的に正解でした。平滑化係数（アタック/リリースの比率）だけをいじって誤魔化そうとしていたら、おそらく共有モードの挙動まで崩してしまっていたと思います。タイムアウトや更新頻度といった「時間軸の前提」がモードによって変わる場合は、係数のチューニングより先に、まず実測して前提そのものを疑うべきだと実感しました。

## 気づき・まとめ

今回の対応を通じて、あらためて感じたことをまとめておきます。

- **「常時起動しておいて、採用するデータだけ切り替える」設計は実装がシンプルになる反面、使っていない側のサービスが律儀に働き続けてしまう罠がある。** 今回のように、裏側で動き続けているサービスには明示的な一時停止の仕組みを用意しておくと安心です。
- **リトライの間隔は「復帰の速さ」と「ログの静かさ」のトレードオフ。** 指数バックオフは一見賢そうに見えますが、ユーザー体験に直結する箇所では固定間隔のほうが素直に良いこともあります。
- **Visual Studio の「例外がスローされました」通知は、catch されていても出ることがある。** 非同期処理の await 継続のたびに first-chance 例外が複数回通知されることがあるので、ログの件数だけで慌てず、実際に catch されているか・ハンドリングされているかを見るのが大事です。
- **世代番号（generation）でイベントの新旧を判定するパターンは、非同期のコールバックが絡む再起動処理との相性が良い。** 意図した停止と予期しない停止を区別できるので、今回のような「自動復旧はしたいけど、意図的な停止では復旧させたくない」というケースにぴったりでした。
- **「機能は引き継ぐ。でも連携先を増やすなら、思い切って作り直したほうが早い。」** WeatherWiser のときも音量メーター・スペクトラムアナライザは表示できていましたが、PlayMuse と確実に連携できるようにするために、ViewModel の分割やサービスの起動・終了ライフサイクルといった内部のつくりを軸から作り直しました。そのついでに見た目も以前よりかっこよくしています。音声キャプチャという「常時動き続ける」機能を本格的に組み込むにあたっては、機能をベースにしつつ土台から作り直すくらいの気持ちで整理するのも悪くないな、と感じています。

PlayMuse と MuseWiser、見た目にはただのレベルメーターの連動ですが、裏側では排他モードならではの細かい調整がいろいろと必要でした。今後、PlayMuse 側で新しい情報（例えば再生中の曲情報など）をパイプで渡したくなったときのために、今回整理した設計をベースに拡張していきたいと思います。