using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace _1210M14R10;

/// <summary>
/// タイトルバー右上のボタン群の並び替え (左クリックを押したまま左右ドラッグ) と並び順の保存・復元。
/// </summary>
public partial class MainWindow
{
    private const double TitleBarDragThresholdPx = 14.0;

    internal static readonly string[] DefaultTitleBarButtonOrder =
    {
        "shelf", "history", "help", "hud", "orb", "maximize", "settings", "capsule", "close"
    };

    private readonly Dictionary<string, Button> _titleBarButtons = new(StringComparer.Ordinal);
    private Button? _dragCandidateButton;
    private Point _dragStartPoint;
    private bool _isDraggingTitleBarButton;
    private bool _isReorderingTitleBarChildren;
    private bool _titleBarOrderChanged;
    private bool _suppressNextTitleBarButtonClick;

    private void InitializeTitleBarButtonReordering()
    {
        _titleBarButtons.Clear();
        _titleBarButtons["shelf"] = TitleBarShelfButton;
        _titleBarButtons["history"] = TitleBarHistoryButton;
        _titleBarButtons["help"] = TitleBarHelpButton;
        _titleBarButtons["hud"] = ToHudTitleButton;
        _titleBarButtons["orb"] = TitleBarOrbButton;
        _titleBarButtons["maximize"] = MaximizeButton;
        _titleBarButtons["settings"] = SettingsTitleButton;
        _titleBarButtons["capsule"] = TitleBarCapsuleButton;
        _titleBarButtons["close"] = TitleBarCloseButton;

        foreach (Button btn in _titleBarButtons.Values)
        {
            btn.PreviewMouseLeftButtonDown += TitleBarButton_PreviewMouseLeftButtonDown;
            btn.PreviewMouseMove += TitleBarButton_PreviewMouseMove;
            btn.PreviewMouseLeftButtonUp += TitleBarButton_PreviewMouseLeftButtonUp;
            btn.LostMouseCapture += TitleBarButton_LostMouseCapture;
            btn.AddHandler(Button.ClickEvent, new RoutedEventHandler(TitleBarButton_SuppressClickIfDragged), handledEventsToo: true);
        }

        ApplyTitleBarButtonOrder();
    }

    /// <summary>設定された並び順 (空なら既定順) を TitleBarButtonsPanel へ反映する。</summary>
    private void ApplyTitleBarButtonOrder()
    {
        if (_titleBarButtons.Count == 0)
        {
            return;
        }

        IReadOnlyList<string> resolved = NormalizeTitleBarOrder(_settings.Ui.TitleBarButtonOrder);
        TitleBarButtonsPanel.Children.Clear();
        foreach (string key in resolved)
        {
            if (_titleBarButtons.TryGetValue(key, out Button? btn))
            {
                TitleBarButtonsPanel.Children.Add(btn);
            }
        }
    }

    internal static List<string> NormalizeTitleBarOrder(IReadOnlyList<string>? savedOrder)
    {
        var result = new List<string>(DefaultTitleBarButtonOrder.Length);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (savedOrder != null)
        {
            foreach (string raw in savedOrder)
            {
                string key = raw?.Trim().ToLowerInvariant() ?? "";
                if (Array.IndexOf(DefaultTitleBarButtonOrder, key) >= 0 && seen.Add(key))
                {
                    result.Add(key);
                }
            }
        }

        foreach (string fallback in DefaultTitleBarButtonOrder)
        {
            if (seen.Add(fallback))
            {
                result.Add(fallback);
            }
        }

        return result;
    }

    private void TitleBarButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Button btn)
        {
            return;
        }

        _dragCandidateButton = btn;
        _dragStartPoint = e.GetPosition(TitleBarButtonsPanel);
        _isDraggingTitleBarButton = false;
        _titleBarOrderChanged = false;
        _suppressNextTitleBarButtonClick = false;
    }

    private void TitleBarButton_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidateButton == null || sender != _dragCandidateButton)
        {
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndTitleBarButtonDrag(commit: false);
            return;
        }

        Point current = e.GetPosition(TitleBarButtonsPanel);
        if (!_isDraggingTitleBarButton)
        {
            if (Math.Abs(current.X - _dragStartPoint.X) < TitleBarDragThresholdPx)
            {
                return;
            }

            _isDraggingTitleBarButton = true;
            _dragCandidateButton.Opacity = 0.65;
            _dragCandidateButton.CaptureMouse();
        }

        ReorderDraggedButtonAt(current.X);
    }

    private void TitleBarButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragCandidateButton == null)
        {
            return;
        }

        bool wasDragging = _isDraggingTitleBarButton;
        bool commit = wasDragging && _titleBarOrderChanged;
        EndTitleBarButtonDrag(commit: commit);
        if (wasDragging)
        {
            // ドラッグ操作として扱った場合のみ Click 発火を抑止する (通常クリック時は ButtonBase へ通す)
            e.Handled = true;
        }
    }

    private void TitleBarButton_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isReorderingTitleBarChildren)
        {
            return;
        }

        if (_isDraggingTitleBarButton)
        {
            EndTitleBarButtonDrag(commit: _titleBarOrderChanged);
        }
    }

    private void TitleBarButton_SuppressClickIfDragged(object sender, RoutedEventArgs e)
    {
        if (_suppressNextTitleBarButtonClick)
        {
            _suppressNextTitleBarButtonClick = false;
            e.Handled = true;
        }
    }

    private void ReorderDraggedButtonAt(double mouseX)
    {
        if (_dragCandidateButton == null)
        {
            return;
        }

        int currentIndex = TitleBarButtonsPanel.Children.IndexOf(_dragCandidateButton);
        if (currentIndex < 0)
        {
            return;
        }

        int targetIndex = currentIndex;
        for (int i = 0; i < TitleBarButtonsPanel.Children.Count; i++)
        {
            if (TitleBarButtonsPanel.Children[i] is not Button other ||
                other == _dragCandidateButton ||
                other.Visibility != Visibility.Visible)
            {
                continue;
            }

            Point topLeft = other.TranslatePoint(new Point(0, 0), TitleBarButtonsPanel);
            double centerX = topLeft.X + (other.ActualWidth * 0.5);
            if (i < currentIndex && mouseX < centerX)
            {
                targetIndex = i;
                break;
            }

            if (i > currentIndex && mouseX > centerX)
            {
                targetIndex = i;
            }
        }

        if (targetIndex != currentIndex)
        {
            // RemoveAt で一時的にビジュアルツリーから外れる際の LostMouseCapture でドラッグが中断されないよう保護する
            _isReorderingTitleBarChildren = true;
            try
            {
                TitleBarButtonsPanel.Children.RemoveAt(currentIndex);
                TitleBarButtonsPanel.Children.Insert(targetIndex, _dragCandidateButton);
                TitleBarButtonsPanel.UpdateLayout();
                _titleBarOrderChanged = true;
                if (_isDraggingTitleBarButton && !_dragCandidateButton.IsMouseCaptured)
                {
                    _dragCandidateButton.CaptureMouse();
                }
            }
            finally
            {
                _isReorderingTitleBarChildren = false;
            }
        }
    }

    private void EndTitleBarButtonDrag(bool commit)
    {
        Button? dragged = _dragCandidateButton;
        bool wasDragging = _isDraggingTitleBarButton;
        bool changed = _titleBarOrderChanged;
        _dragCandidateButton = null;
        _isDraggingTitleBarButton = false;
        _titleBarOrderChanged = false;

        // 通常クリック時 (wasDragging == false) に ReleaseMouseCapture() を呼ぶと、
        // ButtonBase の IsPressed が解除されて Click イベントが発火しなくなるため、
        // ドラッグ状態に入った場合のみキャプチャを解放する。
        if (dragged != null && wasDragging)
        {
            dragged.Opacity = 1.0;
            if (dragged.IsMouseCaptured)
            {
                dragged.ReleaseMouseCapture();
            }
        }

        if (!commit || !changed)
        {
            return;
        }

        _suppressNextTitleBarButtonClick = true;

        List<string> newOrder = new();
        foreach (UIElement child in TitleBarButtonsPanel.Children)
        {
            foreach (KeyValuePair<string, Button> pair in _titleBarButtons)
            {
                if (ReferenceEquals(pair.Value, child))
                {
                    newOrder.Add(pair.Key);
                    break;
                }
            }
        }

        List<string> previousOrder = _settings.Ui.TitleBarButtonOrder;
        _settings.Ui.TitleBarButtonOrder = newOrder;
        SaveUiPreference("titlebar button order", () =>
        {
            _settings.Ui.TitleBarButtonOrder = previousOrder;
            ApplyTitleBarButtonOrder();
        });
    }

    private void SettingsTbResetOrderButton_Click(object sender, RoutedEventArgs e)
    {
        List<string> previousOrder = _settings.Ui.TitleBarButtonOrder;
        _settings.Ui.TitleBarButtonOrder = new List<string>(DefaultTitleBarButtonOrder);
        ApplyTitleBarButtonOrder();
        SaveUiPreference("reset titlebar button order", () =>
        {
            _settings.Ui.TitleBarButtonOrder = previousOrder;
            ApplyTitleBarButtonOrder();
        });
    }
}
