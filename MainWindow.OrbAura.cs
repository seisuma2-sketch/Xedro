using System;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace _1210M14R10;

/// <summary>
/// PC 負荷アンビエント・オーラ (ui.cpu_ambient_aura、既定 ON、右クリックの動作設定で切り替え)。
/// - PC 全体の CPU 使用率 (GetSystemTimes の前回との差) で、オーブのコロナに暖色を混ぜる:
///   0 - 49% = テーマのまま / 50 - 79% = ソーラーアンバー (#F59E0B) を少し / 80% 以上 = フレアオレンジ (#EA580C)。
///   上がる時は 50 / 80%、下がる時は 45 / 75% を境にして (ヒステリシス)、境目でちらつかせない。
/// - 計測は AuraSampleInterval (5 秒) のタイマーで、オーブを表示していて画面が点いている間だけ動かす
///   (カプセル / Full / 格納中 / 画面 OFF / 最小化 / OFF の設定では止める。CLAUDE.md 3章: 必要な状態の間だけ動かす周期タイマー)。
///   1 回の計測は GetSystemTimes を 1 回呼ぶだけで、割り当てはしない。段階が変わった時だけ星を描き直す (それ以外は描かない)。
/// - 色は CapsuleThemePalette の Freeze 済みのコロナ (テーマ色と暖色を混ぜたもの) を選ぶだけ (OrbStarHost.SetAura)。
/// - メモリの負荷は段階の判定に使わない (CPU の段階だけ。指示書の判定表のとおり)。
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan AuraSampleInterval = TimeSpan.FromSeconds(5);
    private const double AuraAmberEnter = 50.0;
    private const double AuraAmberLeave = 45.0;
    private const double AuraFlareEnter = 80.0;
    private const double AuraFlareLeave = 75.0;

    private DispatcherTimer? _auraTimer;
    private OrbAura _orbAura = OrbAura.None;
    private long _auraLastIdle;
    private long _auraLastTotal;
    private bool _auraBaselineValid;

    private bool IsCpuAuraEnabled => _settings.Ui.CpuAmbientAura;

    /// <summary>
    /// 計測を動かすかを今の状態に合わせる (オーブの見た目を更新する時 / モードや画面の状態が変わった時に呼ぶ)。
    /// 止める時はオーラを外して星を描き直す。
    /// </summary>
    private void UpdateCpuAuraSampling()
    {
        bool wanted = IsCpuAuraEnabled && _uiMode == UiMode.FloatingOrb && !_displayOff && IsVisible && WindowState != WindowState.Minimized;
        if (wanted)
        {
            if (_auraTimer == null)
            {
                _auraTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = AuraSampleInterval };
                _auraTimer.Tick += OnAuraTimerTick;
            }

            if (!_auraTimer.IsEnabled)
            {
                // 最初の 1 回は基準を取るだけ (次の計測から使用率を出す)。
                _auraBaselineValid = TryReadSystemTimes(out _auraLastIdle, out _auraLastTotal);
                _auraTimer.Start();
            }

            return;
        }

        if (_auraTimer != null && _auraTimer.IsEnabled)
        {
            _auraTimer.Stop();
        }

        _auraBaselineValid = false;
        SetOrbAura(OrbAura.None);
    }

    private void OnAuraTimerTick(object? sender, EventArgs e)
    {
        if (!TryReadSystemTimes(out long idle, out long total))
        {
            return;
        }

        if (!_auraBaselineValid)
        {
            _auraLastIdle = idle;
            _auraLastTotal = total;
            _auraBaselineValid = true;
            return;
        }

        long idleDelta = idle - _auraLastIdle;
        long totalDelta = total - _auraLastTotal;
        _auraLastIdle = idle;
        _auraLastTotal = total;
        if (totalDelta <= 0)
        {
            return;
        }

        double busy = Math.Clamp(100.0 * (totalDelta - idleDelta) / totalDelta, 0.0, 100.0);
        OrbAura next = _orbAura switch
        {
            OrbAura.Flare => busy < AuraFlareLeave ? (busy >= AuraAmberLeave ? OrbAura.Amber : OrbAura.None) : OrbAura.Flare,
            OrbAura.Amber => busy >= AuraFlareEnter ? OrbAura.Flare : busy < AuraAmberLeave ? OrbAura.None : OrbAura.Amber,
            _ => busy >= AuraFlareEnter ? OrbAura.Flare : busy >= AuraAmberEnter ? OrbAura.Amber : OrbAura.None,
        };
        if (next != _orbAura)
        {
            AppendEvent("[ INFO ] ORB AURA " + next + " (CPU " + busy.ToString("0", CultureInfo.InvariantCulture) + "%)");
            SetOrbAura(next);
        }
    }

    private void SetOrbAura(OrbAura aura)
    {
        if (aura == _orbAura)
        {
            return;
        }

        _orbAura = aura;
        OrbStar.SetAura(aura);
    }

    /// <summary>PC 全体の累積のアイドル時間と、カーネル + ユーザーの合計時間 (100ns 単位。カーネルはアイドルを含む)。</summary>
    private static bool TryReadSystemTimes(out long idle, out long total)
    {
        if (!NativeMethods.GetSystemTimes(out idle, out long kernel, out long user))
        {
            idle = 0;
            total = 0;
            return false;
        }

        total = kernel + user;
        return true;
    }

    /// <summary>右クリックの「PC 負荷オーラ (CPUアンビエント)」: 切り替えて保存し、計測をその場で合わせる。</summary>
    private void ToggleCpuAura()
    {
        bool enabled = !_settings.Ui.CpuAmbientAura;
        _settings.Ui.CpuAmbientAura = enabled;
        SaveUiPreference("cpu ambient aura " + (enabled ? "on" : "off"), () => _settings.Ui.CpuAmbientAura = !enabled);
        UpdateCpuAuraSampling();
    }

    /// <summary>終了時: 計測のタイマーを止めて外す。</summary>
    private void DisposeCpuAura()
    {
        if (_auraTimer != null)
        {
            _auraTimer.Stop();
            _auraTimer.Tick -= OnAuraTimerTick;
            _auraTimer = null;
        }
    }
}
