using System.Text;
using TMPro;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Interaction.Toolkit.UI;

// World-space panel for GripperTeleopPublisher: live status of both grippers, a scrolling plot per gripper
// (detected input vs. command actually sent), a teleop on/off button, and per hand a Franka mode button
// (latch / hold), a pinch/grasp mode button and a gripper type button (qb SoftHand / Franka Hand). Built at runtime and placed relative to the XR Origin,
// in front of the user below eye level, tilted up.
// Labels are ASCII only: the default TMP font has no CJK glyphs.
//
//              Gripper teleop
//   ROS / hand tracking status, 2 lines per gripper
//   [ left gripper plot  : input / sent / source ]
//   [ right gripper plot : input / sent / source ]
//   legend
//   [L Franka: Hold]                [R Franka: Latch]
//   [L hand: Pinch ]  [         ]  [R hand: Pinch ]
//   [L: qb SoftHand]  [Teleop:ON]  [R: Franka Hand]
[RequireComponent(typeof(GripperTeleopPublisher))]
public class GripperTeleopPanel : MonoBehaviour
{
    [Header("Placement (relative to the XR Origin, which sits on the floor)")]
    public Vector3 localPosition = new Vector3(0f, 1.0f, 0.5f);
    [Tooltip("Positive X tilts the panel's face up toward the user")]
    public Vector3 localEulerAngles = new Vector3(40f, 0f, 0f);
    [Tooltip("World size of one canvas unit: 0.001 = 1 mm, so the panel is 0.56 m wide (0.61 m tall with plots, 0.47 m without)")]
    public float unitSize = 0.001f;
    public float refreshInterval = 0.1f;

    [Header("Signal plots (debug)")]
    [Tooltip("Scrolling plot per gripper: detected input, command sent to ROS, input source")]
    public bool showSignalPlots = true;
    [Tooltip("Plot columns per second; the plot shows 300 columns (6 s at 50 Hz)")]
    public float plotSampleRateHz = 50f;

    private const float PanelWidth = 560f;
    private const float ContentWidth = 530f;
    private const float PlotHeight = 70f;
    private static readonly Vector2 ButtonSize = new Vector2(165f, 56f);
    private static readonly Color OffColor = new Color(0.35f, 0.35f, 0.35f, 1f);
    private static readonly Color OnColor = new Color(0.1f, 0.55f, 0.2f, 1f);
    private static readonly Color ModeColor = new Color(0.15f, 0.3f, 0.55f, 1f);
    private static readonly Color QbColor = new Color(0.1f, 0.45f, 0.45f, 1f);
    private static readonly Color FrankaColor = new Color(0.55f, 0.35f, 0.1f, 1f);
    private static readonly Color HoldColor = new Color(0.55f, 0.15f, 0.35f, 1f);

    private sealed class SideControls
    {
        public TextMeshProUGUI ModeLabel;
        public TextMeshProUGUI TypeLabel;
        public Image TypeImage;
        public Button TypeButton;
        public TextMeshProUGUI FrankaLabel;
        public Image FrankaImage;
        public Button FrankaButton;
    }

    private sealed class PlotView
    {
        public GripperSignalPlot Plot;
        public TextMeshProUGUI Label;
        public int RateCount;
        public float RateWindowStart;
        public float RateHz;
    }

    private GripperTeleopPublisher publisher;
    private GameObject panel;
    private TextMeshProUGUI statusText;
    private Image teleopButtonImage;
    private TextMeshProUGUI teleopButtonLabel;
    private readonly SideControls left = new SideControls();
    private readonly SideControls right = new SideControls();
    private PlotView leftPlot;
    private PlotView rightPlot;
    private float plotAccumulator;
    private float nextRefresh;
    private readonly StringBuilder sb = new StringBuilder(768);
    private readonly StringBuilder labelSb = new StringBuilder(128);

    void Awake()
    {
        publisher = GetComponent<GripperTeleopPublisher>();
    }

    void Start()
    {
        BuildPanel();
        Refresh();
    }

    void OnEnable()
    {
        if (panel != null)
            panel.SetActive(true);
    }

    void OnDisable()
    {
        if (panel != null)
            panel.SetActive(false);
    }

    void OnDestroy()
    {
        leftPlot?.Plot.Destroy();
        rightPlot?.Plot.Destroy();
        if (panel != null)
            Destroy(panel);
    }

    void Update()
    {
        float now = Time.unscaledTime;

        if (leftPlot != null)
        {
            float period = 1f / Mathf.Max(plotSampleRateHz, 1f);
            plotAccumulator += Time.unscaledDeltaTime;
            for (int i = 0; i < 4 && plotAccumulator >= period; i++)
            {
                SamplePlots(now);
                plotAccumulator -= period;
            }
            if (plotAccumulator >= period)
                plotAccumulator = 0f;  // after a hitch: drop the backlog
        }

        if (now < nextRefresh)
            return;
        nextRefresh = now + refreshInterval;
        Refresh();
    }

    private void SamplePlots(float now)
    {
        // "Sent" = a message went out within the last ~2.5 publish periods, so the plot rate and the
        // publish rate don't have to line up
        float window = Mathf.Max(0.1f, 2.5f / Mathf.Max(publisher.publishRateHz, 1f));
        SamplePlot(leftPlot, publisher.Left, now, window);
        SamplePlot(rightPlot, publisher.Right, now, window);
    }

    private void SamplePlot(PlotView view, GripperChannel channel, float now, float window)
    {
        bool sent = now - channel.LastSentTime <= window;
        view.Plot.AddSample(channel, sent, channel.LastSentValue, publisher.signal);
    }

    private void Refresh()
    {
        bool teleopOn = publisher.TeleopEnabled;
        teleopButtonLabel.text = teleopOn ? "Teleop:\nON" : "Teleop:\nOFF";
        teleopButtonImage.color = teleopOn ? OnColor : OffColor;
        RefreshSide('L', publisher.Left, left, teleopOn);
        RefreshSide('R', publisher.Right, right, teleopOn);

        sb.Clear();
        sb.Append("<mspace=0.6em>");
        sb.Append("ROS   ").Append(RosStatus()).Append('\n');
        sb.Append("Hands ").Append(publisher.HandTrackingRunning ? "tracking running" : "<color=#ffaa00>no hand subsystem</color>").Append('\n');
        sb.Append('\n');
        AppendChannel('L', publisher.Left);
        AppendChannel('R', publisher.Right);
        sb.Append("</mspace>");
        sb.Append(teleopOn
            ? "<color=#aaaaaa>Gripper type and Franka mode are locked while teleop is on</color>"
            : "<color=#aaaaaa>Teleop off: nothing is sent to the grippers</color>");
        statusText.text = sb.ToString();

        if (leftPlot != null)
        {
            float now = Time.unscaledTime;
            RefreshPlotLabel('L', leftPlot, publisher.Left, now);
            RefreshPlotLabel('R', rightPlot, publisher.Right, now);
        }
    }

    private static void RefreshSide(char side, GripperChannel channel, SideControls controls, bool teleopOn)
    {
        controls.ModeLabel.text = $"{side} hand: {channel.HandMode}";
        controls.TypeLabel.text = $"{side}: {channel.GripperType.DisplayName()}";
        controls.TypeImage.color = channel.GripperType == GripperType.QbSoftHand ? QbColor : FrankaColor;
        controls.TypeButton.interactable = !teleopOn;

        // Only meaningful for a Franka Hand; locked while teleop is on like the type
        controls.FrankaLabel.text = $"{side} Franka: {channel.FrankaMode}";
        controls.FrankaImage.color = channel.FrankaMode == FrankaGraspMode.Hold ? HoldColor : FrankaColor;
        controls.FrankaButton.interactable = !teleopOn && channel.GripperType == GripperType.FrankaHand;
    }

    private string RosStatus()
    {
        var ros = publisher.Connection;
        if (ros == null || !ros.HasConnectionThread)
            return "<color=#ffaa00>not connected</color>";
        // Note: the connector's error flag is shared by all ROSConnections
        return ros.HasConnectionError ? "<color=#ff4444>connection error</color>" : "connected";
    }

    // Plot label, e.g. "L qb SoftHand  sent 0.78  50 Hz  -> qb_softhand/command"
    //               or "R Franka Hand  NOT SENT: teleop off"
    private void RefreshPlotLabel(char side, PlotView view, GripperChannel c, float now)
    {
        float elapsed = now - view.RateWindowStart;
        if (elapsed >= 1f)
        {
            view.RateHz = (c.SentCount - view.RateCount) / elapsed;
            view.RateCount = c.SentCount;
            view.RateWindowStart = now;
        }

        labelSb.Clear();
        labelSb.Append(side).Append(' ').Append(c.GripperType.DisplayName()).Append("  ");

        string reason = NotSendingReason(c);
        if (reason != null)
        {
            labelSb.Append("<color=#ff6666>NOT SENT: ").Append(reason).Append("</color>");
        }
        else
        {
            labelSb.Append("<color=#ffd700>sent ");
            if (float.IsNaN(c.LastSentValue))
                labelSb.Append('-');
            else if (c.GripperType == GripperType.FrankaHand)
                labelSb.Append(c.LastSentValue >= 0.5f ? "CLOSE" : "OPEN");
            else
                labelSb.Append(c.LastSentValue.ToString("0.00"));
            labelSb.Append("</color>  ").Append(view.RateHz.ToString("0")).Append(" Hz  -> ")
                .Append(c.GripperType.RosName()).Append("/command");
            if (publisher.Connection.HasConnectionError)
                labelSb.Append("  <color=#ff4444>(ROS connection error)</color>");
        }
        view.Label.text = labelSb.ToString();
    }

    private string NotSendingReason(GripperChannel c)
    {
        if (!publisher.TeleopEnabled)
            return "teleop off";
        var ros = publisher.Connection;
        if (ros == null || !ros.HasConnectionThread)
            return "ROS not connected";
        if (!c.HasValue)
            return "no input yet";
        return null;
    }

    // Two lines per gripper:
    //   L qb SoftHand PINCH [########--] 0.78
    //     3.2cm  aim 0.92            (or "menu pose: open only" / "menu pinch: held" / "match 0.40")
    //   R Franka Hand CTRL  [##--------] 0.21 OPEN
    //     trig 0.21
    private void AppendChannel(char side, GripperChannel c)
    {
        sb.Append(side).Append(' ').Append(c.GripperType.DisplayName()).Append(' ');
        if (!c.HasValue)
        {
            sb.Append("<color=#aaaaaa>no input yet (nothing sent)</color>\n\n");
            return;
        }

        switch (c.Source)
        {
            case GripperInputSource.Controller: sb.Append("CTRL  "); break;
            case GripperInputSource.HandPinch: sb.Append("PINCH "); break;
            case GripperInputSource.HandGrasp: sb.Append("GRASP "); break;
            default: sb.Append("<color=#ffaa00>NONE</color>  "); break;
        }

        sb.Append('[');
        int filled = Mathf.RoundToInt(c.Output * 10f);
        for (int i = 0; i < 10; i++)
            sb.Append(i < filled ? '#' : '-');
        sb.Append("] ").Append(c.Output.ToString("0.00"));
        if (c.GripperType == GripperType.FrankaHand)
            sb.Append(c.FrankaClosed ? " <color=#ff8844>CLOSE</color>" : " <color=#44ccff>OPEN</color>");
        sb.Append("\n  ");

        switch (c.Source)
        {
            case GripperInputSource.Controller:
                sb.Append("trig ").Append(c.Measure.ToString("0.00"));
                break;
            case GripperInputSource.HandPinch:
                sb.Append((c.Measure * 100f).ToString("0.0")).Append("cm");
                break;
            case GripperInputSource.HandGrasp:
                sb.Append("curl ").Append(c.Measure.ToString("0.00"));
                break;
            default:
                sb.Append("held ").Append(c.HoldSeconds.ToString("0.0")).Append('s');
                break;
        }

        if (c.SystemHold == SystemGestureHold.OpenOnly)
            sb.Append("  <color=#ff9900>menu pose: open only</color>");
        else if (c.SystemHold == SystemGestureHold.Frozen)
            sb.Append("  <color=#ff9900>menu pinch: held</color>");
        else if (c.Source != GripperInputSource.None && !c.IsEngaged)
            sb.Append("  <color=#ffaa00>match ").Append(c.Target.ToString("0.00")).Append("</color>");
        else if (!float.IsNaN(c.MetaPinchStrength) && c.Source != GripperInputSource.Controller)
            sb.Append("  <color=#888888>aim ").Append(c.MetaPinchStrength.ToString("0.00")).Append("</color>");
        sb.Append('\n');
    }

    private void BuildPanel()
    {
        panel = new GameObject("Gripper Teleop Panel", typeof(RectTransform));
        XROrigin origin = FindFirstObjectByType<XROrigin>();
        if (origin != null)
            panel.transform.SetParent(origin.transform, false);
        else
            Debug.LogWarning("GripperTeleopPanel: no XR Origin found, placing the panel in world space");

        // Switch to world space before touching the transform: a new Canvas starts as screen-space and drives it
        var canvas = panel.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.worldCamera = Camera.main;
        panel.AddComponent<GraphicRaycaster>();
        panel.AddComponent<TrackedDeviceGraphicRaycaster>();  // XRI rays and poke

        // Layout from the top: title, status, (plots, legend), buttons anchored at the bottom
        float height = showSignalPlots ? 613f : 465f;
        float top = height * 0.5f;

        var rect = (RectTransform)panel.transform;
        rect.sizeDelta = new Vector2(PanelWidth, height);
        rect.localPosition = localPosition;
        rect.localRotation = Quaternion.Euler(localEulerAngles);
        rect.localScale = Vector3.one * unitSize;

        var background = panel.AddComponent<Image>();
        background.color = new Color(0f, 0f, 0f, 0.8f);

        CreateText(panel.transform, "Title", "Gripper teleop", 24f, FontStyles.Bold,
            TextAlignmentOptions.Top, new Vector2(0f, top - 25f), new Vector2(ContentWidth, 34f));
        statusText = CreateText(panel.transform, "Status", "", 16f, FontStyles.Normal,
            TextAlignmentOptions.TopLeft, new Vector2(0f, top - 133.5f), new Vector2(ContentWidth, 175f));

        if (showSignalPlots)
        {
            leftPlot = CreatePlotView("Left", new Vector2(0f, top - 264f));
            rightPlot = CreatePlotView("Right", new Vector2(0f, top - 342f));
            float seconds = GripperSignalPlot.Width / Mathf.Max(plotSampleRateHz, 1f);
            string legend =
                $"<color=#{Hex(GripperSignalPlot.InputColor)}>== input</color>   " +
                $"<color=#{Hex(GripperSignalPlot.SentColor)}>== sent</color>   " +
                $"<color=#{Hex(GripperSignalPlot.NotSentColor)}>== not sent</color>   " +
                $"<color=#{Hex(GripperSignalPlot.SystemHoldColor)}>## menu</color>   band: " +
                $"<color=#{Hex(GripperSignalPlot.ControllerColor)}>ctrl</color> " +
                $"<color=#{Hex(GripperSignalPlot.PinchColor)}>pinch</color> " +
                $"<color=#{Hex(GripperSignalPlot.GraspColor)}>grasp</color> " +
                $"<color=#{Hex(GripperSignalPlot.NoneColor)}>none</color>   {seconds:0} s";
            CreateText(panel.transform, "Plot Legend", legend, 13f, FontStyles.Normal,
                TextAlignmentOptions.Left, new Vector2(0f, top - 392f), new Vector2(ContentWidth, 22f));
        }

        // Left column = left gripper, right column = right gripper, teleop switch in the middle
        const float column = 185f;
        float row2 = -top + 40f;
        float row1 = row2 + 65f;
        float row0 = row1 + 65f;

        left.FrankaImage = CreateButton(panel.transform, "Left Franka Mode Button", new Vector2(-column, row0),
            ButtonSize, () => publisher.ToggleFrankaMode(Handedness.Left), out left.FrankaLabel);
        left.FrankaButton = left.FrankaImage.GetComponent<Button>();
        right.FrankaImage = CreateButton(panel.transform, "Right Franka Mode Button", new Vector2(column, row0),
            ButtonSize, () => publisher.ToggleFrankaMode(Handedness.Right), out right.FrankaLabel);
        right.FrankaButton = right.FrankaImage.GetComponent<Button>();

        CreateButton(panel.transform, "Left Mode Button", new Vector2(-column, row1), ButtonSize,
            () => publisher.ToggleHandMode(Handedness.Left), out left.ModeLabel).color = ModeColor;
        CreateButton(panel.transform, "Right Mode Button", new Vector2(column, row1), ButtonSize,
            () => publisher.ToggleHandMode(Handedness.Right), out right.ModeLabel).color = ModeColor;

        left.TypeImage = CreateButton(panel.transform, "Left Type Button", new Vector2(-column, row2), ButtonSize,
            () => publisher.ToggleGripperType(Handedness.Left), out left.TypeLabel);
        left.TypeButton = left.TypeImage.GetComponent<Button>();
        right.TypeImage = CreateButton(panel.transform, "Right Type Button", new Vector2(column, row2), ButtonSize,
            () => publisher.ToggleGripperType(Handedness.Right), out right.TypeLabel);
        right.TypeButton = right.TypeImage.GetComponent<Button>();

        teleopButtonImage = CreateButton(panel.transform, "Teleop Button",
            new Vector2(0f, (row1 + row2) * 0.5f), new Vector2(ButtonSize.x, row1 - row2 + ButtonSize.y),
            () => publisher.SetTeleopEnabled(!publisher.TeleopEnabled), out teleopButtonLabel);
        teleopButtonLabel.fontSize = 22f;
    }

    private PlotView CreatePlotView(string side, Vector2 center)
    {
        var view = new PlotView
        {
            Plot = new GripperSignalPlot(panel.transform, side + " Signal Plot", center,
                new Vector2(ContentWidth, PlotHeight)),
            RateWindowStart = Time.unscaledTime,
        };
        // Created after the plot, so it is drawn on top of it
        view.Label = CreateText(panel.transform, side + " Plot Label", "", 14f, FontStyles.Normal,
            TextAlignmentOptions.TopLeft, center, new Vector2(ContentWidth - 10f, PlotHeight - 6f));
        return view;
    }

    private static string Hex(Color32 color)
    {
        return ColorUtility.ToHtmlStringRGB(color);
    }

    private Image CreateButton(Transform parent, string name, Vector2 position, Vector2 size, UnityAction onClick,
        out TextMeshProUGUI label)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image), typeof(Button));
        go.transform.SetParent(parent, false);
        var rect = (RectTransform)go.transform;
        rect.anchoredPosition = position;
        rect.sizeDelta = size;

        var image = go.GetComponent<Image>();
        var button = go.GetComponent<Button>();
        button.targetGraphic = image;
        button.onClick.AddListener(onClick);
        button.onClick.AddListener(Refresh);

        label = CreateText(go.transform, "Label", "", 18f, FontStyles.Bold,
            TextAlignmentOptions.Center, Vector2.zero, size);
        return image;
    }

    private static TextMeshProUGUI CreateText(Transform parent, string name, string text, float fontSize,
        FontStyles style, TextAlignmentOptions alignment, Vector2 position, Vector2 size)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.transform.SetParent(parent, false);
        var rect = (RectTransform)go.transform;
        rect.anchoredPosition = position;
        rect.sizeDelta = size;

        var tmp = go.AddComponent<TextMeshProUGUI>();
        tmp.text = text;
        tmp.fontSize = fontSize;
        tmp.fontStyle = style;
        tmp.alignment = alignment;
        tmp.color = Color.white;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.raycastTarget = false;
        return tmp;
    }
}
