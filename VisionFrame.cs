using System;
using System.Text.Json;

namespace _1210M14R10;

/// <summary>vision_engine.py の gesture フィールド (仕様書 4.2 / 4.3)。</summary>
public enum VisionGesture : byte
{
    None,
    Point,
    OpenPalm,
    Pinch,
    MiddlePinch,
    RightClickPose,
    Fist,
    GrabFist,
    ThrowCharge,
    ThrowRelease,
    SwipeLeft,
    SwipeRight,
    Push,
    Unknown,
}

/// <summary>vision_engine.py の status パケット。</summary>
public enum VisionStatus : byte
{
    Unknown,
    Awake,
    Sleep,
    Error,
    Exit,
    /// <summary>認識しにくい理由の変化 (reason = OK / DARK / FAR / LOW_CONFIDENCE。変化した時だけ届く)。</summary>
    Quality,
}

/// <summary>手が認識されにくい理由 (仕様書 4.4)。</summary>
public enum VisionQuality : byte
{
    Ok,
    /// <summary>照明が暗すぎる (フレームの平均輝度が低い)。</summary>
    Dark,
    /// <summary>手が小さく写っている (カメラから遠い)。</summary>
    Far,
    /// <summary>認識の信頼度が低い (逆光など)。</summary>
    LowConfidence,
}

public enum VisionPacketKind : byte
{
    Invalid,
    Frame,
    Status,
}

/// <summary>
/// UDP 50060 のジェスチャーフレーム 1 件 (仕様書 4.3)。
/// 受信スレッドと UI スレッドの間で使い回す再利用バッファで、毎パケットの new を行わない。
/// </summary>
public sealed class VisionFrame
{
    public const int LandmarkCount = HandRadarHost.LandmarkCount;

    private readonly float[] _landmarks = new float[LandmarkCount * 2];

    public bool Hand { get; internal set; }
    public float X { get; internal set; }
    public float Y { get; internal set; }
    public float RawX { get; internal set; }
    public float RawY { get; internal set; }
    public VisionGesture Gesture { get; internal set; }
    public bool IsPinch { get; internal set; }
    public bool IsMiddlePinch { get; internal set; }
    public bool IsFist { get; internal set; }
    public bool IsOpenPalm { get; internal set; }
    public bool IsGrabFist { get; internal set; }
    public bool IsThrowCharge { get; internal set; }
    public bool IsThrowRelease { get; internal set; }
    public bool IsSwipeLeft { get; internal set; }
    public bool IsSwipeRight { get; internal set; }
    public float HandSizeRatio { get; internal set; }
    public float Scale { get; internal set; }
    public int Mode { get; internal set; }
    public float Fps { get; internal set; }
    public double Timestamp { get; internal set; }

    /// <summary>受信したランドマーク点数 (0 または 21)。</summary>
    public int PointCount { get; internal set; }

    /// <summary>正規化座標 x0, y0, x1, y1, ... (PointCount * 2 要素)。</summary>
    public ReadOnlySpan<float> Landmarks => _landmarks.AsSpan(0, PointCount * 2);

    /// <summary>1 フレームだけ発火するイベント系ジェスチャーか。</summary>
    public static bool IsOneShot(VisionGesture gesture) => gesture is
        VisionGesture.ThrowRelease or VisionGesture.SwipeLeft or VisionGesture.SwipeRight or
        VisionGesture.RightClickPose or VisionGesture.Push;

    internal void Reset()
    {
        Hand = false;
        X = Y = RawX = RawY = 0f;
        Gesture = VisionGesture.None;
        IsPinch = IsMiddlePinch = IsFist = IsOpenPalm = IsGrabFist = false;
        IsThrowCharge = IsThrowRelease = IsSwipeLeft = IsSwipeRight = false;
        HandSizeRatio = Scale = Fps = 0f;
        Mode = 0;
        Timestamp = 0;
        PointCount = 0;
    }

    internal void SetLandmark(int index, float x, float y)
    {
        _landmarks[index * 2] = x;
        _landmarks[(index * 2) + 1] = y;
    }
}

/// <summary>
/// UDP 50060 パケットの Utf8JsonReader による直接解析 (中間オブジェクトを生成しない)。
/// </summary>
internal static class VisionPacketParser
{
    public static VisionPacketKind Parse(ReadOnlySpan<byte> json, VisionFrame frame, out VisionStatus status, out string? reason)
    {
        status = VisionStatus.Unknown;
        reason = null;
        frame.Reset();
        bool hasStatus = false;
        bool hasHand = false;
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 8 });
        try
        {
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return VisionPacketKind.Invalid;
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    return VisionPacketKind.Invalid;
                }

                if (reader.ValueTextEquals("status"u8))
                {
                    reader.Read();
                    status = ReadStatus(ref reader);
                    hasStatus = true;
                }
                else if (reader.ValueTextEquals("reason"u8))
                {
                    reader.Read();
                    reason = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                else if (reader.ValueTextEquals("hand"u8))
                {
                    frame.Hand = ReadBool(ref reader);
                    hasHand = true;
                }
                else if (reader.ValueTextEquals("x"u8))
                {
                    frame.X = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("y"u8))
                {
                    frame.Y = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("raw_x"u8))
                {
                    frame.RawX = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("raw_y"u8))
                {
                    frame.RawY = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("gesture"u8))
                {
                    reader.Read();
                    frame.Gesture = ReadGesture(ref reader);
                }
                else if (reader.ValueTextEquals("is_pinch"u8))
                {
                    frame.IsPinch = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_middle_pinch"u8))
                {
                    frame.IsMiddlePinch = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_fist"u8))
                {
                    frame.IsFist = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_open_palm"u8))
                {
                    frame.IsOpenPalm = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_grab_fist"u8))
                {
                    frame.IsGrabFist = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_throw_charge"u8))
                {
                    frame.IsThrowCharge = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_throw_release"u8))
                {
                    frame.IsThrowRelease = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_swipe_left"u8))
                {
                    frame.IsSwipeLeft = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("is_swipe_right"u8))
                {
                    frame.IsSwipeRight = ReadBool(ref reader);
                }
                else if (reader.ValueTextEquals("hand_size_ratio"u8))
                {
                    frame.HandSizeRatio = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("scale"u8))
                {
                    frame.Scale = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("mode"u8))
                {
                    reader.Read();
                    frame.Mode = reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int mode) ? mode : 0;
                }
                else if (reader.ValueTextEquals("fps"u8))
                {
                    frame.Fps = ReadFloat(ref reader);
                }
                else if (reader.ValueTextEquals("timestamp"u8))
                {
                    reader.Read();
                    frame.Timestamp = reader.TokenType == JsonTokenType.Number ? reader.GetDouble() : 0;
                }
                else if (reader.ValueTextEquals("landmarks"u8))
                {
                    reader.Read();
                    if (!ReadLandmarks(ref reader, frame))
                    {
                        return VisionPacketKind.Invalid;
                    }
                }
                else
                {
                    // is_throw / is_swipe_l / is_swipe_r は別名のため読み飛ばす。未知のキーも同様。
                    reader.Read();
                    reader.Skip();
                }
            }
        }
        catch (JsonException)
        {
            return VisionPacketKind.Invalid;
        }
        catch (FormatException)
        {
            return VisionPacketKind.Invalid;
        }
        catch (InvalidOperationException)
        {
            return VisionPacketKind.Invalid;
        }

        if (hasStatus)
        {
            return VisionPacketKind.Status;
        }

        return hasHand ? VisionPacketKind.Frame : VisionPacketKind.Invalid;
    }

    private static bool ReadBool(ref Utf8JsonReader reader)
    {
        reader.Read();
        return reader.TokenType == JsonTokenType.True;
    }

    private static float ReadFloat(ref Utf8JsonReader reader)
    {
        reader.Read();
        return reader.TokenType == JsonTokenType.Number ? reader.GetSingle() : 0f;
    }

    private static bool ReadLandmarks(ref Utf8JsonReader reader, VisionFrame frame)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return true;
        }

        int count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                break;
            }

            if (reader.TokenType != JsonTokenType.StartArray)
            {
                return false;
            }

            reader.Read();
            float x = reader.TokenType == JsonTokenType.Number ? reader.GetSingle() : 0f;
            reader.Read();
            float y = reader.TokenType == JsonTokenType.Number ? reader.GetSingle() : 0f;

            // 3 要素目以降 (z 等) が付いていても読み飛ばす。
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                reader.Skip();
            }

            if (count < VisionFrame.LandmarkCount)
            {
                frame.SetLandmark(count, x, y);
            }

            count++;
        }

        frame.PointCount = count >= VisionFrame.LandmarkCount ? VisionFrame.LandmarkCount : 0;
        return true;
    }

    private static VisionStatus ReadStatus(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return VisionStatus.Unknown;
        }

        if (reader.ValueTextEquals("AWAKE"u8))
        {
            return VisionStatus.Awake;
        }

        if (reader.ValueTextEquals("SLEEP"u8))
        {
            return VisionStatus.Sleep;
        }

        if (reader.ValueTextEquals("ERROR"u8))
        {
            return VisionStatus.Error;
        }

        if (reader.ValueTextEquals("QUALITY"u8))
        {
            return VisionStatus.Quality;
        }

        return reader.ValueTextEquals("EXIT"u8) ? VisionStatus.Exit : VisionStatus.Unknown;
    }

    private static VisionGesture ReadGesture(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            return VisionGesture.Unknown;
        }

        if (reader.ValueTextEquals("POINT"u8))
        {
            return VisionGesture.Point;
        }

        if (reader.ValueTextEquals("OPEN_PALM"u8))
        {
            return VisionGesture.OpenPalm;
        }

        if (reader.ValueTextEquals("PINCH"u8))
        {
            return VisionGesture.Pinch;
        }

        if (reader.ValueTextEquals("MIDDLE_PINCH"u8))
        {
            return VisionGesture.MiddlePinch;
        }

        if (reader.ValueTextEquals("RIGHT_CLICK_POSE"u8))
        {
            return VisionGesture.RightClickPose;
        }

        if (reader.ValueTextEquals("FIST"u8))
        {
            return VisionGesture.Fist;
        }

        if (reader.ValueTextEquals("GRAB_FIST"u8))
        {
            return VisionGesture.GrabFist;
        }

        if (reader.ValueTextEquals("THROW_CHARGE"u8))
        {
            return VisionGesture.ThrowCharge;
        }

        if (reader.ValueTextEquals("THROW_RELEASE"u8))
        {
            return VisionGesture.ThrowRelease;
        }

        if (reader.ValueTextEquals("SWIPE_LEFT"u8))
        {
            return VisionGesture.SwipeLeft;
        }

        if (reader.ValueTextEquals("SWIPE_RIGHT"u8))
        {
            return VisionGesture.SwipeRight;
        }

        if (reader.ValueTextEquals("PUSH"u8))
        {
            return VisionGesture.Push;
        }

        return reader.ValueTextEquals("NONE"u8) ? VisionGesture.None : VisionGesture.Unknown;
    }
}
