using System;
using System.Windows;
using System.Windows.Media;

namespace _1210M14R10;

/// <summary>
/// 手のランドマーク (21 点) のホログラム描画ホスト (仕様書 3.8)。
/// 単一の DrawingVisual + Frozen Brush / Pen + 再利用 StreamGeometry によるゼロアロケーション描画。
/// 毎フレームの呼び出し経路 (UpdateLandmarks -> RenderHand) では参照型の new を行わない。
/// </summary>
public sealed class HandRadarHost : FrameworkElement
{
    public const int LandmarkCount = 21;
    public const int CoordinateCount = LandmarkCount * 2;

    // カメラ画像のアスペクト比 (320 x 240)
    private const double SourceAspect = 4.0 / 3.0;

    // MediaPipe Hands の接続 (21 ボーン)。手首 0, 親指 1-4, 人差し指 5-8, 中指 9-12, 薬指 13-16, 小指 17-20。
    private static readonly int[] s_connectionFrom = { 0, 1, 2, 3, 0, 5, 6, 7, 5, 9, 10, 11, 9, 13, 14, 15, 13, 17, 18, 19, 0 };
    private static readonly int[] s_connectionTo = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 17 };

    // 事前にフリーズされた再利用ブラシ・ペン (変更通知オーバーヘッド 0)
    private static readonly SolidColorBrush s_brushPalmPolygon = CreateFrozenBrush(Color.FromArgb(24, 132, 204, 22));
    private static readonly Pen s_penPalmOutline = CreateFrozenPen(Color.FromArgb(80, 163, 230, 53), 1.0);
    private static readonly Pen s_penBoneGlow = CreateFrozenPen(Color.FromArgb(56, 132, 204, 22), 6.0);
    private static readonly Pen s_penBoneCore = CreateFrozenPen(Color.FromArgb(235, 163, 230, 53), 1.6);
    private static readonly SolidColorBrush s_brushJoint = CreateFrozenBrush(Color.FromArgb(255, 16, 18, 20));
    private static readonly Pen s_penJoint = CreateFrozenPen(Color.FromArgb(255, 163, 230, 53), 1.2);
    private static readonly SolidColorBrush s_brushTip = CreateFrozenBrush(Color.FromArgb(255, 163, 230, 53));
    private static readonly Pen s_penGrid = CreateFrozenPen(Color.FromArgb(26, 163, 230, 53), 1.0);
    private static readonly Pen s_penGridStrong = CreateFrozenPen(Color.FromArgb(56, 132, 204, 22), 1.0);
    private static readonly Pen s_penFrame = CreateFrozenPen(Color.FromArgb(110, 132, 204, 22), 1.5);

    // THROW_CHARGE 中: 明度・彩度を上げた発光色 (ボーンを太く、手のひらを濃く)
    private static readonly SolidColorBrush s_brushPalmCharge = CreateFrozenBrush(Color.FromArgb(70, 190, 242, 100));
    private static readonly Pen s_penPalmOutlineCharge = CreateFrozenPen(Color.FromArgb(200, 217, 249, 157), 1.4);
    private static readonly Pen s_penBoneGlowCharge = CreateFrozenPen(Color.FromArgb(120, 190, 242, 100), 9.0);
    private static readonly Pen s_penBoneCoreCharge = CreateFrozenPen(Color.FromArgb(255, 236, 252, 203), 2.2);
    private static readonly Pen s_penJointCharge = CreateFrozenPen(Color.FromArgb(255, 236, 252, 203), 1.4);
    private static readonly SolidColorBrush s_brushTipCharge = CreateFrozenBrush(Color.FromArgb(255, 236, 252, 203));

    private readonly VisualCollection _children;
    private readonly DrawingVisual _gridVisual = new();
    private readonly DrawingVisual _handVisual = new();
    private readonly StreamGeometry _reusablePalmGeometry = new();
    private readonly Point[] _radarPts = new Point[LandmarkCount];
    private readonly float[] _normalized = new float[CoordinateCount];
    private bool _handVisible;
    private bool _charging;

    public HandRadarHost()
    {
        _children = new VisualCollection(this) { _gridVisual, _handVisual };
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
    }

    public bool IsHandVisible => _handVisible;

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    /// <summary>
    /// 正規化座標 (x0, y0, x1, y1, ... 計 42 要素, 0.0-1.0) で手を描画する。
    /// 要素数が足りない場合は手を消去する。
    /// </summary>
    /// <param name="charging">THROW_CHARGE 中なら true (発光色で描画する)。</param>
    public void UpdateLandmarks(ReadOnlySpan<float> normalizedXy, bool charging)
    {
        if (normalizedXy.Length < CoordinateCount)
        {
            ClearHand();
            return;
        }

        normalizedXy[..CoordinateCount].CopyTo(_normalized);
        _handVisible = true;
        _charging = charging;
        RenderHand();
    }

    /// <summary>手の描画を消去する (既に消去済みなら何もしない)。</summary>
    public void ClearHand()
    {
        if (!_handVisible)
        {
            return;
        }

        _handVisible = false;
        RenderHand();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        RenderGrid();
        RenderHand();
    }

    private Rect ComputeViewport()
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 0 || height <= 0)
        {
            return Rect.Empty;
        }

        double viewWidth = width;
        double viewHeight = width / SourceAspect;
        if (viewHeight > height)
        {
            viewHeight = height;
            viewWidth = height * SourceAspect;
        }

        return new Rect((width - viewWidth) / 2.0, (height - viewHeight) / 2.0, viewWidth, viewHeight);
    }

    private void RenderGrid()
    {
        Rect viewport = ComputeViewport();
        using DrawingContext dc = _gridVisual.RenderOpen();
        if (viewport.IsEmpty)
        {
            return;
        }

        var center = new Point(viewport.X + (viewport.Width / 2.0), viewport.Y + (viewport.Height / 2.0));
        double radius = Math.Min(viewport.Width, viewport.Height) / 2.0;

        // 同心円レーダー
        for (int ring = 1; ring <= 4; ring++)
        {
            double r = radius * ring / 4.0;
            dc.DrawEllipse(null, ring == 4 ? s_penGridStrong : s_penGrid, center, r, r);
        }

        // 十字線
        dc.DrawLine(s_penGrid, new Point(viewport.Left, center.Y), new Point(viewport.Right, center.Y));
        dc.DrawLine(s_penGrid, new Point(center.X, viewport.Top), new Point(center.X, viewport.Bottom));

        // コーナーブラケット
        double arm = Math.Min(viewport.Width, viewport.Height) * 0.06;
        DrawCorner(dc, viewport.TopLeft, arm, arm);
        DrawCorner(dc, viewport.TopRight, -arm, arm);
        DrawCorner(dc, viewport.BottomLeft, arm, -arm);
        DrawCorner(dc, viewport.BottomRight, -arm, -arm);
    }

    private static void DrawCorner(DrawingContext dc, Point corner, double dx, double dy)
    {
        dc.DrawLine(s_penFrame, corner, new Point(corner.X + dx, corner.Y));
        dc.DrawLine(s_penFrame, corner, new Point(corner.X, corner.Y + dy));
    }

    private void RenderHand()
    {
        Rect viewport = ComputeViewport();
        using DrawingContext dc = _handVisual.RenderOpen();
        if (!_handVisible || viewport.IsEmpty)
        {
            return;
        }

        for (int i = 0; i < LandmarkCount; i++)
        {
            _radarPts[i] = new Point(
                viewport.X + (Math.Clamp(_normalized[i * 2], 0f, 1f) * viewport.Width),
                viewport.Y + (Math.Clamp(_normalized[(i * 2) + 1], 0f, 1f) * viewport.Height));
        }

        // 1. 手のひらポリゴン
        _reusablePalmGeometry.Clear();
        using (StreamGeometryContext ctx = _reusablePalmGeometry.Open())
        {
            ctx.BeginFigure(_radarPts[0], true, true);
            ctx.LineTo(_radarPts[5], true, true);
            ctx.LineTo(_radarPts[9], true, true);
            ctx.LineTo(_radarPts[13], true, true);
            ctx.LineTo(_radarPts[17], true, true);
        }

        // 状態に応じて事前生成済みの Frozen ブラシ / ペンを選ぶだけ (毎フレームの生成なし)。
        bool charging = _charging;
        Pen boneGlow = charging ? s_penBoneGlowCharge : s_penBoneGlow;
        Pen boneCore = charging ? s_penBoneCoreCharge : s_penBoneCore;
        Pen joint = charging ? s_penJointCharge : s_penJoint;
        SolidColorBrush tip = charging ? s_brushTipCharge : s_brushTip;
        dc.DrawGeometry(
            charging ? s_brushPalmCharge : s_brushPalmPolygon,
            charging ? s_penPalmOutlineCharge : s_penPalmOutline,
            _reusablePalmGeometry);

        // 2. 21 ボーン二重線 (グロー + コア)
        for (int i = 0; i < s_connectionFrom.Length; i++)
        {
            dc.DrawLine(boneGlow, _radarPts[s_connectionFrom[i]], _radarPts[s_connectionTo[i]]);
            dc.DrawLine(boneCore, _radarPts[s_connectionFrom[i]], _radarPts[s_connectionTo[i]]);
        }

        // 3. 関節リング (指先は塗りつぶし)
        for (int i = 0; i < LandmarkCount; i++)
        {
            bool isTip = i == 4 || i == 8 || i == 12 || i == 16 || i == 20;
            if (isTip)
            {
                dc.DrawEllipse(tip, null, _radarPts[i], charging ? 5.0 : 4.0, charging ? 5.0 : 4.0);
            }
            else
            {
                dc.DrawEllipse(s_brushJoint, joint, _radarPts[i], 3.0, 3.0);
            }
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Pen CreateFrozenPen(Color color, double thickness)
    {
        var pen = new Pen(CreateFrozenBrush(color), thickness)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }
}
