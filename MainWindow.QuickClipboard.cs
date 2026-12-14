using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Animation;

namespace _1210M14R10;

/// <summary>
/// クリップボード簡易共有 (Bluetooth近接) と、コピー時の発光フィードバック演出。
/// </summary>
public partial class MainWindow
{
    private const string CapsuleCopyBannerTimerId = "clipboard.copy.banner";
    private static readonly TimeSpan CopyFeedbackCooldown = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan CapsuleCopyBannerDuration = TimeSpan.FromMilliseconds(2500);

    private DateTime _lastCopyFeedbackUtc;
    private string? _lastCopiedTextForQuickShare;
    private QuickClipboardShareWindow? _quickShareWindow;

    /// <summary>
    /// ローカルのテキストコピー検知時に呼ばれる発光フィードバック。
    /// - オーブ状態: コア発光 + 波紋リング (クリスタル・パルス 0.6 秒)
    /// - カプセル状態: エッジ光沢 (0.5 秒) + ミニ通知帯 (2.5 秒)
    /// </summary>
    private void TriggerCopyFeedback(string copiedText)
    {
        _lastCopiedTextForQuickShare = copiedText;

        DateTime now = DateTime.UtcNow;
        if (now - _lastCopyFeedbackUtc < CopyFeedbackCooldown)
        {
            return;
        }
        _lastCopyFeedbackUtc = now;

        if (_uiMode == UiMode.FloatingOrb)
        {
            PlayOrbCopyPulse();
        }
        else if (_uiMode == UiMode.MiniCapsule)
        {
            PlayCapsuleCopyShimmer(copiedText);
        }
    }

    private void PlayOrbCopyPulse()
    {
        if (OrbCopyFlash == null || OrbCopyRipple == null || OrbCopyRippleScale == null)
        {
            return;
        }

        // コア発光: 0 -> 0.95 (80ms) -> 0 (520ms)
        var flashAnim = new DoubleAnimationUsingKeyFrames();
        flashAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        flashAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(80))));
        flashAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600)))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
        OrbCopyFlash.BeginAnimation(OpacityProperty, flashAnim);

        // 波紋リング: スケール 1.0 -> 1.85 / 不透明度 0.9 -> 0.0 (600ms)
        var scaleAnim = new DoubleAnimation(1.0, 1.85, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        var opacityAnim = new DoubleAnimation(0.9, 0.0, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        };
        OrbCopyRippleScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, scaleAnim);
        OrbCopyRippleScale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, scaleAnim);
        OrbCopyRipple.BeginAnimation(OpacityProperty, opacityAnim);
    }

    private void PlayCapsuleCopyShimmer(string copiedText)
    {
        if (CapsuleCopyShimmer != null)
        {
            var shimmerAnim = new DoubleAnimationUsingKeyFrames();
            shimmerAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            shimmerAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.95, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(100))));
            shimmerAnim.KeyFrames.Add(new EasingDoubleKeyFrame(0.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(500)))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
            CapsuleCopyShimmer.BeginAnimation(OpacityProperty, shimmerAnim);
        }

        if (CapsuleCopyBanner != null)
        {
            string singleLine = copiedText.Replace("\r", " ").Replace("\n", " ").Trim();
            if (singleLine.Length > 36)
            {
                singleLine = singleLine[..36] + "...";
            }

            CapsuleCopyBannerTitle.Text = $"コピーしました ({copiedText.Length}文字)";
            CapsuleCopyBannerPreview.Text = singleLine;
            CapsuleCopyQuickSendButton.Visibility =
                _settings.Clipboard.QuickShareEnabled && _peers.Count > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;

            CapsuleCopyBanner.Visibility = Visibility.Visible;
            TickScheduler.Schedule(CapsuleCopyBannerTimerId, CapsuleCopyBannerDuration, HideCapsuleCopyBanner, repeating: false, pauseOnSuspend: true);
        }
    }

    private void HideCapsuleCopyBanner()
    {
        TickScheduler.Cancel(CapsuleCopyBannerTimerId);
        if (CapsuleCopyBanner != null)
        {
            CapsuleCopyBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void QuickClipboardShareButton_Click(object sender, RoutedEventArgs e)
    {
        HideCapsuleCopyBanner();
        OpenQuickClipboardSharePopover();
    }

    /// <summary>送信先選択ポップオーバー（クイックビーム・シェルフ）を開く。</summary>
    private void OpenQuickClipboardSharePopover()
    {
        if (!_settings.Clipboard.QuickShareEnabled)
        {
            return;
        }

        string? text = _lastCopiedTextForQuickShare;
        try
        {
            if (Clipboard.ContainsText())
            {
                string current = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(current))
                {
                    text = current;
                }
            }
        }
        catch
        {
            // クリップボード使用中は直近コピーテキストを利用する。
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var targets = new List<QuickClipboardShareWindow.TargetPeer>();
        foreach (PeerInfo p in _peers)
        {
            bool hasBle = (p.Sources & PeerSource.Ble) != 0;
            bool isTrusted = _p2p.SessionPeerName != null &&
                             P2PNetworkEngine.IsSamePeerName(_p2p.SessionPeerName, p.MachineName);
            if (!_settings.Clipboard.QuickShareAcceptNearby && !isTrusted && !hasBle)
            {
                continue;
            }

            string distance = hasBle
                ? (p.Rssi >= -60 ? "BLE近接 (とても近い)" : p.Rssi >= -78 ? "BLE近接 (近い)" : "BLE近接 (中距離)")
                : "LAN検出";
            string transport = p.Address != null ? "LAN高速" : "Bluetooth";

            targets.Add(new QuickClipboardShareWindow.TargetPeer(
                p.MachineName,
                p.MachineName,
                distance,
                transport,
                isTrusted));
        }

        try
        {
            _quickShareWindow?.Close();
        }
        catch
        {
            // 無視。
        }

        string payload = text;
        _quickShareWindow = new QuickClipboardShareWindow(
            payload,
            payload.Length,
            targets,
            peer => _ = SendQuickClipboardToPeerAsync(peer, payload));
        _quickShareWindow.ShowNear(new Rect(Left, Top, ActualWidth, ActualHeight));
    }

    private async Task SendQuickClipboardToPeerAsync(QuickClipboardShareWindow.TargetPeer target, string text)
    {
        try
        {
            bool ok = await _p2p.SendClipboardTextAsync(text).ConfigureAwait(false);
            if (!ok)
            {
                // 未接続の場合は対象ピアへの接続を試みてから再送する。
                PeerInfo? discovered = null;
                await Dispatcher.InvokeAsync(() =>
                {
                    foreach (PeerInfo p in _peers)
                    {
                        if (P2PNetworkEngine.IsSamePeerName(p.MachineName, target.PeerId))
                        {
                            discovered = p;
                            break;
                        }
                    }
                });

                if (discovered != null)
                {
                    await _p2p.SwitchOrConnectAsync(discovered).ConfigureAwait(false);
                    await _p2p.SendClipboardTextAsync(text).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            AppEventLog.Write(DateTime.Now, $"[ WARN ] QuickClipboard send failed: {ex.Message}");
        }
    }
}
