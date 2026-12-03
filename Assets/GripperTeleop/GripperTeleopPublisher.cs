using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.Hands;
using Unity.Robotics.ROSTCPConnector;
using RosMessageTypes.Std;

// Left hand → left gripper, right hand → right gripper. Each hand uses its controller trigger while
// that controller is tracked, otherwise the tracked hand (pinch or grasp mode). Per side, the gripper type
// picks the command topic and message (docs/Gripper_ROS_Interface.md):
//   <ns>/qb_softhand/command  std_msgs/Float64  closure 0 = open .. 1 = closed   (qb SoftHand Research)
//   <ns>/franka_hand/command  std_msgs/Bool     true = close (grasp), false = open (Franka Hand)
//   <ns>/teleop_source        std_msgs/UInt8    0 none, 1 controller, 2 hand pinch, 3 hand grasp
//   <ns>/gripper_type         std_msgs/String   "qb_softhand" | "franka_hand"
// Nothing is sent until teleop is enabled.
public class GripperTeleopPublisher : MonoBehaviour
{
    private const int ControlPort = 10001;
    private const string LeftModeKey = "GripperTeleop.LeftHandMode";
    private const string RightModeKey = "GripperTeleop.RightHandMode";
    private const string LeftTypeKey = "GripperTeleop.LeftGripperType";
    private const string RightTypeKey = "GripperTeleop.RightGripperType";
    private const string LeftFrankaModeKey = "GripperTeleop.LeftFrankaMode";
    private const string RightFrankaModeKey = "GripperTeleop.RightFrankaMode";

    [Header("ROS")]
    [Tooltip("ROSConnection of the control endpoint (port 10001). If empty, the ROSConnection on port 10001 in the scene is used.")]
    public ROSConnection ros;
    [Tooltip("All topics of the left gripper live under this namespace")]
    public string leftNamespace = "/garmi/left_gripper";
    [Tooltip("All topics of the right gripper live under this namespace")]
    public string rightNamespace = "/garmi/right_gripper";
    [Tooltip("Rate of the command topic of the selected gripper type")]
    public float publishRateHz = 50f;
    [Tooltip("teleop_source and gripper_type are sent when they change and at this rate")]
    public float statusHeartbeatHz = 2f;

    [Header("Teleop")]
    [Tooltip("Keep off for the real robot: nothing is published until teleop is enabled on the VR panel")]
    public bool enableOnStart = false;
    [Tooltip("Used until chosen on the VR panel; that choice is remembered across app starts")]
    public HandTrackingMode defaultLeftHandMode = HandTrackingMode.Pinch;
    public HandTrackingMode defaultRightHandMode = HandTrackingMode.Pinch;
    [Tooltip("Used until chosen on the VR panel; that choice is remembered across app starts")]
    public GripperType defaultLeftGripper = GripperType.QbSoftHand;
    public GripperType defaultRightGripper = GripperType.QbSoftHand;
    [Tooltip("Franka Hand only. Latch: close / open at the two thresholds. Hold: open as soon as the hand loosens. " +
             "Used until chosen on the VR panel; that choice is remembered across app starts")]
    public FrankaGraspMode defaultLeftFrankaMode = FrankaGraspMode.Latch;
    public FrankaGraspMode defaultRightFrankaMode = FrankaGraspMode.Latch;
    public GripperSignalSettings signal = new GripperSignalSettings();

    public GripperChannel Left { get; private set; }
    public GripperChannel Right { get; private set; }
    public bool TeleopEnabled { get; private set; }
    public bool HandTrackingRunning => hands != null && hands.running;
    public ROSConnection Connection => ros;

    private sealed class SideTopics
    {
        public readonly string QbCommand;
        public readonly string FrankaCommand;
        public readonly string Source;
        public readonly string Type;
        public int LastSentSource = -1;
        public int LastSentType = -1;

        public SideTopics(string ns)
        {
            ns = ns.TrimEnd('/');
            QbCommand = $"{ns}/{GripperType.QbSoftHand.RosName()}/command";
            FrankaCommand = $"{ns}/{GripperType.FrankaHand.RosName()}/command";
            Source = ns + "/teleop_source";
            Type = ns + "/gripper_type";
        }
    }

    private static readonly List<XRHandSubsystem> SubsystemBuffer = new List<XRHandSubsystem>();
    private XRHandSubsystem hands;
    private SideTopics leftTopics;
    private SideTopics rightTopics;
    private float nextCommandTime;
    private float nextHeartbeatTime;

    void Awake()
    {
        // All three enums have the values 0 and 1
        Left = new GripperChannel(Handedness.Left,
            (HandTrackingMode)Load(LeftModeKey, (int)defaultLeftHandMode),
            (GripperType)Load(LeftTypeKey, (int)defaultLeftGripper),
            (FrankaGraspMode)Load(LeftFrankaModeKey, (int)defaultLeftFrankaMode));
        Right = new GripperChannel(Handedness.Right,
            (HandTrackingMode)Load(RightModeKey, (int)defaultRightHandMode),
            (GripperType)Load(RightTypeKey, (int)defaultRightGripper),
            (FrankaGraspMode)Load(RightFrankaModeKey, (int)defaultRightFrankaMode));
        TeleopEnabled = enableOnStart;
    }

    void OnEnable()
    {
        Left.EnableInput();
        Right.EnableInput();
    }

    void OnDisable()
    {
        Left.DisableInput();
        Right.DisableInput();
    }

    void OnDestroy()
    {
        Left.Dispose();
        Right.Dispose();
    }

    void Start()
    {
        ResolveConnection();
        leftTopics = new SideTopics(leftNamespace);
        rightTopics = new SideTopics(rightNamespace);
        foreach (SideTopics t in new[] { leftTopics, rightTopics })
        {
            ros.RegisterPublisher<Float64Msg>(t.QbCommand);
            ros.RegisterPublisher<BoolMsg>(t.FrankaCommand);
            ros.RegisterPublisher<UInt8Msg>(t.Source);
            ros.RegisterPublisher<StringMsg>(t.Type);
        }
    }

    void Update()
    {
        if (hands == null || !hands.running)
            hands = FindRunningHandSubsystem();

        float now = Time.unscaledTime;
        float dt = Time.unscaledDeltaTime;
        // Channels keep running while teleop is off, so the panel shows live values before enabling
        Left.Update(hands, signal, now, dt);
        Right.Update(hands, signal, now, dt);

        if (!TeleopEnabled || !ros.HasConnectionThread)
            return;

        if (now >= nextCommandTime)
        {
            PublishCommand(Left, leftTopics);
            PublishCommand(Right, rightTopics);

            float period = 1f / Mathf.Max(publishRateHz, 1f);
            nextCommandTime += period;
            if (nextCommandTime < now)
                nextCommandTime = now + period;  // fell behind: skip instead of bursting
        }

        bool heartbeat = now >= nextHeartbeatTime;
        if (heartbeat)
            nextHeartbeatTime = now + 1f / Mathf.Max(statusHeartbeatHz, 0.1f);
        PublishStatus(Left, leftTopics, heartbeat);
        PublishStatus(Right, rightTopics, heartbeat);
    }

    public void SetTeleopEnabled(bool enable)
    {
        if (enable == TeleopEnabled)
            return;
        TeleopEnabled = enable;

        // Send everything right away
        nextCommandTime = 0f;
        nextHeartbeatTime = 0f;
        foreach (SideTopics t in new[] { leftTopics, rightTopics })
        {
            if (t == null)
                continue;
            t.LastSentSource = -1;
            t.LastSentType = -1;
        }
        Debug.Log($"GripperTeleop: teleop {(enable ? "enabled" : "disabled")}");
    }

    public GripperChannel GetChannel(Handedness handedness)
    {
        return handedness == Handedness.Left ? Left : Right;
    }

    public void SetHandMode(Handedness handedness, HandTrackingMode mode)
    {
        GetChannel(handedness).HandMode = mode;
        Save(handedness == Handedness.Left ? LeftModeKey : RightModeKey, (int)mode);
    }

    public void ToggleHandMode(Handedness handedness)
    {
        HandTrackingMode current = GetChannel(handedness).HandMode;
        SetHandMode(handedness, current == HandTrackingMode.Pinch ? HandTrackingMode.Grasp : HandTrackingMode.Pinch);
    }

    // Only while teleop is off: the type must match the mounted gripper, so it is never changed mid-operation
    public bool SetGripperType(Handedness handedness, GripperType type)
    {
        if (TeleopEnabled)
            return false;
        GetChannel(handedness).GripperType = type;
        Save(handedness == Handedness.Left ? LeftTypeKey : RightTypeKey, (int)type);
        return true;
    }

    public bool ToggleGripperType(Handedness handedness)
    {
        GripperType current = GetChannel(handedness).GripperType;
        return SetGripperType(handedness,
            current == GripperType.QbSoftHand ? GripperType.FrankaHand : GripperType.QbSoftHand);
    }

    // Only while teleop is off: switching latch -> hold with a half-open hand would open a gripper that holds something
    public bool SetFrankaMode(Handedness handedness, FrankaGraspMode mode)
    {
        if (TeleopEnabled)
            return false;
        GetChannel(handedness).FrankaMode = mode;
        Save(handedness == Handedness.Left ? LeftFrankaModeKey : RightFrankaModeKey, (int)mode);
        return true;
    }

    public bool ToggleFrankaMode(Handedness handedness)
    {
        FrankaGraspMode current = GetChannel(handedness).FrankaMode;
        return SetFrankaMode(handedness,
            current == FrankaGraspMode.Latch ? FrankaGraspMode.Hold : FrankaGraspMode.Latch);
    }

    private void PublishCommand(GripperChannel channel, SideTopics topics)
    {
        // Before the first valid input there is no meaningful command; sending one could open the gripper
        if (!channel.HasValue)
            return;

        if (channel.GripperType == GripperType.QbSoftHand)
        {
            ros.Publish(topics.QbCommand, new Float64Msg(channel.Output));
            channel.RecordSent(channel.Output, Time.unscaledTime);
        }
        else
        {
            ros.Publish(topics.FrankaCommand, new BoolMsg(channel.FrankaClosed));
            channel.RecordSent(channel.FrankaClosed ? 1f : 0f, Time.unscaledTime);
        }
    }

    private void PublishStatus(GripperChannel channel, SideTopics topics, bool heartbeat)
    {
        int source = (int)channel.Source;
        if (heartbeat || source != topics.LastSentSource)
        {
            ros.Publish(topics.Source, new UInt8Msg((byte)source));
            topics.LastSentSource = source;
        }

        int type = (int)channel.GripperType;
        if (heartbeat || type != topics.LastSentType)
        {
            ros.Publish(topics.Type, new StringMsg(channel.GripperType.RosName()));
            topics.LastSentType = type;
        }
    }

    private void ResolveConnection()
    {
        if (ros != null)
            return;

        foreach (ROSConnection connection in FindObjectsByType<ROSConnection>(FindObjectsSortMode.None))
        {
            if (connection.RosPort == ControlPort)
            {
                ros = connection;
                return;
            }
        }

        ros = ROSConnection.GetOrCreateInstance();
        Debug.LogWarning($"GripperTeleop: no ROSConnection on port {ControlPort} found, using {ros.name}:{ros.RosPort}");
    }

    private static XRHandSubsystem FindRunningHandSubsystem()
    {
        SubsystemManager.GetSubsystems(SubsystemBuffer);
        foreach (XRHandSubsystem subsystem in SubsystemBuffer)
        {
            if (subsystem.running)
                return subsystem;
        }
        return null;
    }

    private static int Load(string key, int fallback)
    {
        int value = PlayerPrefs.GetInt(key, fallback);
        return value == 0 || value == 1 ? value : fallback;
    }

    private static void Save(string key, int value)
    {
        PlayerPrefs.SetInt(key, value);
        PlayerPrefs.Save();
    }
}
