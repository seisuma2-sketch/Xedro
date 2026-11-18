using System;
using System.Diagnostics;
using System.Globalization;
using System.Windows;

namespace _1210M14R10;

/// <summary>
/// MiniCapsule のリキッド HUD (送受信中だけ状態チップの代わりに出す)。
/// - 波の描画は CapsuleLiquidHost (DrawingVisual、最大 15 FPS) が行い、送受信中で MiniCapsule が見えている間だけ動かす。
///   転送の終了 / 取り消し / モード変更で即座に止める (0 FPS)。
/// - 液体の向き: 手を握って投げた (THROW_RELEASE) 送信は、溜め始めから放すまでの手の横移動で 右 / 左 / 前方 を決める。
///   ボタン / ドラッグ&ドロップ / 一括送信 / 受信は前方 (下から上へ)。接続相手の物理的な方向は取得できないため使わない。
/// - 文字 (% / 経路 / 転送量 / 速度 / 経過) は 1% 刻みの進捗通知と状態変化の時だけ書き換える (描画ループでは文字列を作らない)。
/// </summary>
public partial class MainWindow
{
    /// <summary>溜め始めから放すまでに、手がこれ以上 (正規化座標、鏡像のカメラ画像の幅 = 1.0) 横へ動けば左右の投擲とみなす。</summary>
    private const float ThrowSideThreshold = 0.07f;
    /// <summary>投擲の向きを、その直後に始まった送信にだけ使う有効時間 (放したのに送信されなかった向きを後のボタン送信へ持ち越さない)。</summary>
    private static readonly TimeSpan ThrowDirectionLifetime = TimeSpan.FromSeconds(3);
    /// <summary>溜めの終わりのフレームが THROW_RELEASE のイベントより先に届いた場合に、その横移動を使う有効時間。</summary>
    private static readonly TimeSpan ChargeEndLifetime = TimeSpan.FromSeconds(1.5);

    private bool _liquidChargeTracking;
    private float _liquidChargeStartX;
    private float _liquidLastHandX;
    private float _liquidChargeDx;
    private long _liquidChargeEndTimestamp;
    private LiquidDirection _liquidThrowDirection = LiquidDirection.Up;
    private long _liquidThrowTimestamp;
    private bool _liquidShown;

    // 転送の値 (TrackTransferRate が 1% 刻みの進捗通知ごとに更新する)。
    private long _xferTransferred;
    private long _xferTotal;
    private double _xferBytesPerSecond;
    private P2PLinkKind _xferRoute;

    /// <summary>
    /// 毎フレーム (OnVisionFrame) 呼ばれる: 溜め (THROW_CHARGE) を始めた時の手の横位置と、直近の横位置を覚える。
    /// 値型のフィールドを書くだけで、割り当ては行わない。
    /// </summary>
    private void TrackThrowDirection(VisionFrame frame, bool charging)
    {
        if (charging && frame.Hand)
        {
            if (!_liquidChargeTracking)
            {
                _liquidChargeTracking = true;
                _liquidChargeStartX = frame.X;
            }

            _liquidLastHandX = frame.X;
            return;
        }

        if (_liquidChargeTracking)
        {
            // 溜めが終わった (放した / 手が外れた): 放した瞬間の位置までの横移動を覚えておく。
            // THROW_RELEASE のイベントはこのフレームより先にも後にも届きうるため、どちらの順でも同じ向きになるようにする。
            _liquidChargeTracking = false;
            float endX = frame.Hand ? frame.X : _liquidLastHandX;
            _liquidChargeDx = endX - _liquidChargeStartX;
            _liquidChargeEndTimestamp = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>THROW_RELEASE の時に呼ぶ: 溜め始めから放すまでの横移動で、この投擲の液体の向きを決める。</summary>
    private void CaptureThrowDirection()
    {
        float dx = _liquidChargeTracking
            ? _liquidLastHandX - _liquidChargeStartX
            : _liquidChargeEndTimestamp != 0 && Stopwatch.GetElapsedTime(_liquidChargeEndTimestamp) <= ChargeEndLifetime ? _liquidChargeDx : 0f;
        _liquidChargeEndTimestamp = 0;
        _liquidThrowDirection = dx >= ThrowSideThreshold
            ? LiquidDirection.Right
            : dx <= -ThrowSideThreshold ? LiquidDirection.Left : LiquidDirection.Up;
        _liquidThrowTimestamp = Stopwatch.GetTimestamp();
    }

    /// <summary>今始まった転送の液体の向き (投擲の直後の送信だけ投げた向き、それ以外は下から上)。</summary>
    private LiquidDirection ResolveLiquidDirection()
    {
        bool recentThrow = _throwSending &&
                           _liquidThrowTimestamp != 0 &&
                           Stopwatch.GetElapsedTime(_liquidThrowTimestamp) <= ThrowDirectionLifetime;
        _liquidThrowTimestamp = 0;
        return recentThrow ? _liquidThrowDirection : LiquidDirection.Up;
    }

    /// <summary>
    /// 送受信の状態 / 進捗が変わった時 (UpdateCapsuleProgress) に呼ぶ。MiniCapsule で送受信中ならリキッド HUD を出して波を動かし、
    /// それ以外は即座に止めて状態チップへ戻す。
    /// </summary>
    private void UpdateCapsuleLiquid(bool active, double fraction)
    {
        // ドロップゾーン / ミニ承認を出している間と、カプセルが見えていない間は波を動かさない。
        bool show = active && _uiMode == UiMode.MiniCapsule && IsVisible && WindowState != WindowState.Minimized &&
                    !_capsuleDragOver && _shownApproval == null;
        if (show)
        {
            if (!_liquidShown)
            {
                _liquidShown = true;
                CapsuleLiquid.Start(ResolveLiquidDirection(), fraction);
                UpdateCapsuleRows();
            }
            else
            {
                CapsuleLiquid.SetProgress(fraction);
            }

            UpdateCapsuleTransferText(fraction);
            return;
        }

        if (_liquidShown)
        {
            _liquidShown = false;
            CapsuleLiquid.Stop();
            UpdateCapsuleRows();
        }
    }

    /// <summary>リキッド HUD の文字: 左に大きく %、右上に「転送中 (経路)」、右下に 転送量 / 全体 | 速度 | 経過。</summary>
    private void UpdateCapsuleTransferText(double fraction)
    {
        int percent = (int)(Math.Clamp(double.IsFinite(fraction) ? fraction : 0.0, 0.0, 1.0) * 100);
        CapsuleTransferPercent.Text = percent.ToString(CultureInfo.InvariantCulture) + "%";
        // 経路と転送速度モードを明示する (例: 転送中 | WFD (Stable) / 転送中 | BT (Bluetooth))。
        CapsuleTransferTitle.Text = "転送中 | " + _p2p.DescribeRouteMode(_xferRoute);

        TimeSpan elapsed = _xferRateStartTimestamp != 0 ? Stopwatch.GetElapsedTime(_xferRateStartTimestamp) : TimeSpan.Zero;
        string speed = _xferBytesPerSecond > 0.0
            ? (_xferBytesPerSecond / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture)
            : "-";
        CapsuleTransferStats.Text =
            P2PNetworkEngine.FormatBytes(_xferTransferred) + " / " + P2PNetworkEngine.FormatBytes(_xferTotal) +
            " | 速度 " + speed + " MB/s" +
            " | 経過 " + FormatLiquidElapsed(elapsed);
    }

    private static string FormatLiquidElapsed(TimeSpan elapsed)
    {
        long seconds = Math.Max(0L, (long)elapsed.TotalSeconds);
        return seconds >= 3600
            ? (seconds / 3600).ToString(CultureInfo.InvariantCulture) + ":" + (seconds / 60 % 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture)
            : (seconds / 60).ToString("00", CultureInfo.InvariantCulture) + ":" + (seconds % 60).ToString("00", CultureInfo.InvariantCulture);
    }
}
