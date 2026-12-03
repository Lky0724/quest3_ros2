using UnityEngine;
using UnityEngine.UI;

// Scrolling strip chart of one gripper channel, for debugging in VR. One texture column per sample;
// the newest sample is on the right. Scrolling only shifts the UVs (texture wraps), no pixel copying.
//   cyan          input closure detected from the trigger / hand (gap = no valid input)
//   yellow        command actually published to ROS
//   grey          command computed but not sent (teleop off, not connected, ...)
//   bottom band   input source: blue controller, green pinch, purple grasp, red none
//   orange shade  output limited by the Meta menu gesture (pinch: open only, grasp: held)
//   thin lines    0 and 1; orange: Franka open (latch) or release (hold) / close thresholds (Franka Hand only)
public class GripperSignalPlot
{
    public const int Width = 300;  // number of samples shown
    private const int Height = 64;
    private const int BandHeight = 4;
    private const int PlotBottom = BandHeight + 3;
    private const int PlotTop = Height - 3;

    public static readonly Color32 InputColor = new Color32(0, 229, 255, 255);
    public static readonly Color32 SentColor = new Color32(255, 215, 0, 255);
    public static readonly Color32 NotSentColor = new Color32(120, 120, 120, 255);
    public static readonly Color32 NoneColor = new Color32(200, 50, 50, 255);
    public static readonly Color32 ControllerColor = new Color32(60, 120, 255, 255);
    public static readonly Color32 PinchColor = new Color32(60, 200, 90, 255);
    public static readonly Color32 GraspColor = new Color32(180, 90, 220, 255);
    public static readonly Color32 SystemHoldColor = new Color32(255, 140, 0, 255);
    private static readonly Color32 SystemHoldBackground = new Color32(70, 40, 5, 235);
    private static readonly Color32 Background = new Color32(16, 16, 20, 235);
    private static readonly Color32 GridColor = new Color32(70, 70, 80, 255);
    private static readonly Color32 ThresholdColor = new Color32(130, 90, 40, 255);

    private readonly Texture2D texture;
    private readonly RawImage image;
    private readonly Color32[] column = new Color32[Height];
    private int head;
    private int previousInputY = -1;
    private int previousCommandY = -1;

    public GripperSignalPlot(Transform parent, string name, Vector2 position, Vector2 size)
    {
        texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false)
        {
            name = name,
            filterMode = FilterMode.Point,
            wrapMode = TextureWrapMode.Repeat,
        };
        var pixels = new Color32[Width * Height];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = Background;
        texture.SetPixels32(pixels);
        texture.Apply(false);

        var go = new GameObject(name, typeof(RectTransform), typeof(RawImage));
        go.transform.SetParent(parent, false);
        var rect = (RectTransform)go.transform;
        rect.anchoredPosition = position;
        rect.sizeDelta = size;
        image = go.GetComponent<RawImage>();
        image.texture = texture;
        image.raycastTarget = false;
    }

    /// <param name="sent">Whether a command was published for this side just now.</param>
    /// <param name="sentValue">The published value (Franka: 1 = close, 0 = open).</param>
    public void AddSample(GripperChannel channel, bool sent, float sentValue, GripperSignalSettings settings)
    {
        Color32 background = channel.SystemHold != SystemGestureHold.None ? SystemHoldBackground : Background;
        for (int y = 0; y < Height; y++)
            column[y] = background;
        column[ToY(0f)] = GridColor;
        column[ToY(1f)] = GridColor;
        if (channel.GripperType == GripperType.FrankaHand)
        {
            column[ToY(settings.FrankaReleaseThreshold(channel.FrankaMode))] = ThresholdColor;
            column[ToY(settings.frankaCloseThreshold)] = ThresholdColor;
        }

        Color32 band = SourceColor(channel.Source);
        for (int y = 0; y < BandHeight; y++)
            column[y] = band;

        // Command first, so the input line stays visible on top of it
        if (channel.HasValue)
        {
            float command = sent ? sentValue
                : channel.GripperType == GripperType.FrankaHand ? (channel.FrankaClosed ? 1f : 0f)
                : channel.Output;
            DrawTrace(ref previousCommandY, ToY(command), sent ? SentColor : NotSentColor);
        }
        else
        {
            previousCommandY = -1;
        }

        if (!float.IsNaN(channel.Target))
            DrawTrace(ref previousInputY, ToY(channel.Target), InputColor);
        else
            previousInputY = -1;

        texture.SetPixels32(head, 0, 1, Height, column);
        texture.Apply(false);
        head = (head + 1) % Width;
        // Leftmost visible column = oldest sample
        image.uvRect = new Rect((float)head / Width, 0f, 1f, 1f);
    }

    public void Destroy()
    {
        Object.Destroy(texture);
    }

    public static Color32 SourceColor(GripperInputSource source)
    {
        switch (source)
        {
            case GripperInputSource.Controller: return ControllerColor;
            case GripperInputSource.HandPinch: return PinchColor;
            case GripperInputSource.HandGrasp: return GraspColor;
            default: return NoneColor;
        }
    }

    // Vertical segment from the previous sample's height, 2 px thick, so steps stay connected
    private void DrawTrace(ref int previousY, int y, Color32 color)
    {
        int from = previousY < 0 ? y : previousY;
        int low = Mathf.Min(from, y);
        int high = Mathf.Max(from, y) + 1;
        for (int i = low; i <= high; i++)
            column[i] = color;
        previousY = y;
    }

    private static int ToY(float value)
    {
        return PlotBottom + Mathf.RoundToInt(Mathf.Clamp01(value) * (PlotTop - 1 - PlotBottom));
    }
}
