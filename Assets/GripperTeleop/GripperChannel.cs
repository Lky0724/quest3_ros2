using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.XR.Hands;
using UnityEngine.XR.Hands.Gestures;

public enum HandTrackingMode
{
    Pinch = 0,  // thumb tip – index tip distance
    Grasp = 1,  // mean curl of index, middle, ring and little finger
}

// Values are the UInt8 published on .../teleop_source
public enum GripperInputSource : byte
{
    None = 0,
    Controller = 1,
    HandPinch = 2,
    HandGrasp = 3,
}

// The gripper mounted on a side; decides which command topic and message type are used
public enum GripperType
{
    QbSoftHand = 0,  // continuous closure, std_msgs/Float64 on .../qb_softhand/command
    FrankaHand = 1,  // open / close only, std_msgs/Bool on .../franka_hand/command
}

public static class GripperTypeExtensions
{
    // String published on .../gripper_type, also the topic sub-namespace
    public static string RosName(this GripperType type)
    {
        return type == GripperType.QbSoftHand ? "qb_softhand" : "franka_hand";
    }

    public static string DisplayName(this GripperType type)
    {
        return type == GripperType.QbSoftHand ? "qb SoftHand" : "Franka Hand";
    }
}

[Serializable]
public class GripperSignalSettings
{
    [Header("Pinch mode: thumb tip – index tip distance (m)")]
    [Tooltip("Distance read as fully open (0)")]
    public float pinchOpenDistance = 0.08f;
    [Tooltip("Distance read as fully closed (1)")]
    public float pinchClosedDistance = 0.015f;

    [Header("Grasp mode: mean full curl of 4 fingers (0 = straight, 1 = fully curled)")]
    [Tooltip("Curl read as fully open (0)")]
    public float graspOpenCurl = 0.15f;
    [Tooltip("Curl read as fully closed (1)")]
    public float graspClosedCurl = 0.85f;

    [Header("Hand tracking smoothing (1€ filter, not used for the trigger)")]
    [Tooltip("Cutoff in Hz when the hand is still; lower = smoother but laggier")]
    public float handMinCutoff = 1.0f;
    [Tooltip("Cutoff increase with speed; higher = less lag on fast moves")]
    public float handBeta = 0.5f;

    [Header("Output")]
    [Tooltip("Inputs below this map to 0 and above 1 - this map to 1, so the gripper can reach fully open and fully closed")]
    [Range(0f, 0.3f)] public float deadband = 0.05f;
    [Tooltip("Max output change per second (1 = full stroke in 1 s)")]
    public float maxRatePerSecond = 3f;

    [Header("Source changes")]
    [Tooltip("When the input source changes (or comes back after a loss), hold the output until the new input reaches the held value, so the gripper does not open or close by itself")]
    public bool catchOnSourceChange = true;
    [Tooltip("How close the new input must come to the held value to take over")]
    [Range(0.01f, 0.3f)] public float catchTolerance = 0.08f;
    [Tooltip("A loss of the same source shorter than this (s) is treated as a flicker: no catch needed")]
    public float reacquireGraceSeconds = 0.3f;

    [Header("Franka Hand: open / close only, with hysteresis on the closure")]
    [Tooltip("Closure at or above this commands close (grasp)")]
    [Range(0.5f, 1f)] public float frankaCloseThreshold = 0.7f;
    [Tooltip("Closure at or below this commands open")]
    [Range(0f, 0.5f)] public float frankaOpenThreshold = 0.3f;
}

// One hand → one gripper: reads the controller trigger or the tracked hand, picks the active
// source and turns it into a smoothed, rate-limited closure (0 = fully open, 1 = fully closed).
public class GripperChannel : IDisposable
{
    private static readonly XRHandFingerID[] CurlFingers =
    {
        XRHandFingerID.Index, XRHandFingerID.Middle, XRHandFingerID.Ring, XRHandFingerID.Little,
    };

    public Handedness Handedness { get; }
    public HandTrackingMode HandMode { get; set; }
    public GripperType GripperType { get; set; }

    public GripperInputSource Source { get; private set; }
    // False until a source has been valid once; nothing is published before that
    public bool HasValue { get; private set; }
    // Closure command (qb SoftHand); held while no source is valid
    public float Output { get; private set; }
    // Open / close command (Franka Hand): Output through a hysteresis, so it only flips on clear moves
    public bool FrankaClosed { get; private set; }
    // What the current source asks for (after filter and deadband); NaN if no source
    public float Target { get; private set; } = float.NaN;
    // False while waiting for a new source to catch the held output
    public bool IsEngaged { get; private set; }
    // Raw reading of the current source: trigger 0..1, pinch distance in m, or mean curl; NaN if no source
    public float Measure { get; private set; } = float.NaN;
    // The runtime's own index pinch strength (Meta Hand Tracking Aim), for comparison only; NaN if unavailable
    public float MetaPinchStrength { get; private set; } = float.NaN;
    // Seconds since the last valid input while the output is being held
    public float HoldSeconds => Source == GripperInputSource.None && HasValue ? Time.unscaledTime - lastValidTime : 0f;

    // What GripperTeleopPublisher actually published for this side (for the debug plot)
    public int SentCount { get; private set; }
    public float LastSentValue { get; private set; } = float.NaN;  // Franka: 1 = close, 0 = open
    public float LastSentTime { get; private set; } = float.NegativeInfinity;

    public void RecordSent(float value, float time)
    {
        SentCount++;
        LastSentValue = value;
        LastSentTime = time;
    }

    private readonly InputAction triggerAction;
    private readonly InputAction controllerTrackedAction;
    private readonly OneEuroFilter handFilter = new OneEuroFilter();

    private GripperInputSource lastValidSource = GripperInputSource.None;
    private float lastValidTime = float.NegativeInfinity;
    private float catchSign;

    public GripperChannel(Handedness handedness, HandTrackingMode handMode, GripperType gripperType)
    {
        Handedness = handedness;
        HandMode = handMode;
        GripperType = gripperType;

        string side = handedness == Handedness.Left ? "Left" : "Right";
        // <XRController> matches the Touch controllers only: the hand-tracking devices
        // (MetaAimHand, XRHandDevice) are TrackedDevices, not XRControllers
        triggerAction = new InputAction($"{side} Gripper Trigger", InputActionType.Value,
            $"<XRController>{{{side}Hand}}/{{Trigger}}", expectedControlType: "Axis");
        controllerTrackedAction = new InputAction($"{side} Gripper Controller Tracked", InputActionType.Button,
            $"<XRController>{{{side}Hand}}/isTracked");
    }

    public void EnableInput()
    {
        triggerAction.Enable();
        controllerTrackedAction.Enable();
    }

    public void DisableInput()
    {
        triggerAction.Disable();
        controllerTrackedAction.Disable();
    }

    public void Dispose()
    {
        triggerAction.Dispose();
        controllerTrackedAction.Dispose();
    }

    public void Update(XRHandSubsystem hands, GripperSignalSettings s, float time, float deltaTime)
    {
        MetaPinchStrength = ReadMetaAim(out bool systemGesture);

        // 1. Pick the source: controller first, then the tracked hand
        var source = GripperInputSource.None;
        float measure = float.NaN;
        float raw = 0f;

        if (controllerTrackedAction.IsPressed())
        {
            source = GripperInputSource.Controller;
            measure = triggerAction.ReadValue<float>();
            raw = measure;
        }
        // Palm-toward-face pinch opens the Meta system menu: not a gripper command
        else if (!systemGesture && hands != null && TryReadHand(hands, s, out measure, out raw))
        {
            source = HandMode == HandTrackingMode.Pinch ? GripperInputSource.HandPinch : GripperInputSource.HandGrasp;
        }

        Source = source;
        Measure = measure;

        if (source == GripperInputSource.None)
        {
            // Hold the last output: a hand leaving the cameras' view must not open the gripper.
            // IsEngaged is kept, so a flicker shorter than the grace period resumes directly.
            Target = float.NaN;
            return;
        }

        // A short loss of the same source is a tracking flicker, anything else is a source change
        bool continuing = source == lastValidSource && time - lastValidTime <= s.reacquireGraceSeconds;

        // 2. Smooth hand tracking (the trigger is clean enough)
        if (source != GripperInputSource.Controller)
        {
            if (!continuing)
                handFilter.Reset();
            raw = handFilter.Filter(raw, time, s.handMinCutoff, s.handBeta);
        }

        // 3. Deadband at both ends, rescaled so the output stays continuous
        float target = Mathf.InverseLerp(s.deadband, 1f - s.deadband, raw);
        Target = target;

        // 4. Takeover and rate limit
        if (!HasValue)
        {
            HasValue = true;
            Output = target;
            IsEngaged = true;
            FrankaClosed = Output >= 0.5f;
        }
        else if (!continuing)
        {
            IsEngaged = !s.catchOnSourceChange || Mathf.Abs(target - Output) <= s.catchTolerance;
            catchSign = Mathf.Sign(target - Output);
        }
        else if (!IsEngaged
                 && (Mathf.Abs(target - Output) <= s.catchTolerance || Mathf.Sign(target - Output) != catchSign))
        {
            // Close enough to, or moved across, the held value
            IsEngaged = true;
        }

        if (IsEngaged)
            Output = Mathf.MoveTowards(Output, target, s.maxRatePerSecond * deltaTime);

        // 5. Franka Hand: only flip when the closure clearly crosses a threshold. Computed for both
        //    gripper types, so switching the type never starts from a stale state.
        if (Output >= s.frankaCloseThreshold)
            FrankaClosed = true;
        else if (Output <= s.frankaOpenThreshold)
            FrankaClosed = false;

        lastValidSource = source;
        lastValidTime = time;
    }

    private bool TryReadHand(XRHandSubsystem hands, GripperSignalSettings s, out float measure, out float closure)
    {
        measure = float.NaN;
        closure = 0f;

        XRHand hand = Handedness == Handedness.Left ? hands.leftHand : hands.rightHand;
        if (!hand.isTracked)
            return false;

        if (HandMode == HandTrackingMode.Pinch)
        {
            if (!hand.GetJoint(XRHandJointID.ThumbTip).TryGetPose(out Pose thumb)
                || !hand.GetJoint(XRHandJointID.IndexTip).TryGetPose(out Pose index))
                return false;

            measure = Vector3.Distance(thumb.position, index.position);
            closure = Mathf.InverseLerp(s.pinchOpenDistance, s.pinchClosedDistance, measure);
            return true;
        }

        float sum = 0f;
        int count = 0;
        foreach (XRHandFingerID finger in CurlFingers)
        {
            if (hand.CalculateFingerShape(finger, XRFingerShapeTypes.FullCurl).TryGetFullCurl(out float curl))
            {
                sum += curl;
                count++;
            }
        }
        if (count < 3)
            return false;

        measure = sum / count;
        closure = Mathf.InverseLerp(s.graspOpenCurl, s.graspClosedCurl, measure);
        return true;
    }

    private float ReadMetaAim(out bool systemGesture)
    {
        systemGesture = false;
        MetaAimHand aim = Handedness == Handedness.Left ? MetaAimHand.left : MetaAimHand.right;
        if (aim == null || !aim.added)
            return float.NaN;

        var flags = (MetaAimFlags)aim.aimFlags.ReadValue();
        systemGesture = (flags & MetaAimFlags.SystemGesture) != 0;
        if ((flags & MetaAimFlags.Computed) == 0)
            return float.NaN;
        return aim.pinchStrengthIndex.ReadValue();
    }
}
