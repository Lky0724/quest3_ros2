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

// How the closure becomes the Franka Hand's open / close command
public enum FrankaGraspMode
{
    Latch = 0,  // close above frankaCloseThreshold, open below frankaOpenThreshold, keep the state in between
    Hold = 1,   // close above frankaCloseThreshold, open as soon as the hand loosens below frankaHoldReleaseThreshold
}

// How the Meta system gesture limits a hand's output. Only the hand that owns the Meta menu is affected
// (the dominant hand); the other hand's palm pinch is just the app's menu button and is not blocked.
public enum SystemGestureHold
{
    None = 0,
    OpenOnly = 1,  // pinch mode, palm toward the headset: the next pinch would press the Meta button
    Frozen = 2,    // grasp mode while the Meta button pinch is registered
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

    [Header("Meta system gesture (palm toward the headset + pinch: Meta menu, pinch and hold: recenter)")]
    [Tooltip("Keep the Meta menu / recenter pinch of the dominant hand from moving its gripper, without dropping the hand input. " +
             "Pinch mode: while the palm faces the headset the gripper can open but not close. " +
             "Grasp mode: the output is held only while the menu pinch itself is registered. " +
             "The other hand's palm pinch is only the app's menu button (unused) and is never blocked.")]
    public bool guardSystemGesture = true;

    [Header("Franka Hand: open / close only, with hysteresis on the closure")]
    [Tooltip("Both modes: closure at or above this commands close (grasp)")]
    [Range(0.5f, 1f)] public float frankaCloseThreshold = 0.8f;
    [Tooltip("Latch mode: closure at or below this commands open (wider gap to the close threshold = less sensitive)")]
    [Range(0f, 0.5f)] public float frankaOpenThreshold = 0.2f;
    [Tooltip("Hold mode: closure at or below this commands open, so loosening the hand releases the gripper. " +
             "Keep it a bit below the close threshold, or tracking noise toggles the gripper")]
    [Range(0.3f, 1f)] public float frankaHoldReleaseThreshold = 0.65f;

    public float FrankaReleaseThreshold(FrankaGraspMode mode)
    {
        return mode == FrankaGraspMode.Hold ? frankaHoldReleaseThreshold : frankaOpenThreshold;
    }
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
    public FrankaGraspMode FrankaMode { get; set; }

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
    // Meta system gesture in progress on this hand (palm toward the headset, or its pinch not yet released)
    public bool SystemGestureActive { get; private set; }
    // This hand owns the Meta menu / recenter gesture (the dominant hand; Quest default: right)
    public bool OwnsSystemMenu => Handedness == systemMenuHand;
    // How the system gesture currently limits the output (see SystemGestureHold)
    public SystemGestureHold SystemHold { get; private set; }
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
    private SystemGestureHold lastValidHold = SystemGestureHold.None;
    private float lastValidTime = float.NegativeInfinity;
    private float catchSign;

    // Reported by the runtime through the DominantHand aim flag of the dominant hand; shared by both channels
    private static Handedness systemMenuHand = Handedness.Right;

    public GripperChannel(Handedness handedness, HandTrackingMode handMode, GripperType gripperType,
        FrankaGraspMode frankaMode)
    {
        Handedness = handedness;
        HandMode = handMode;
        GripperType = gripperType;
        FrankaMode = frankaMode;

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
        MetaAimFlags aimFlags = ReadMetaAim();
        UpdateSystemGesture(aimFlags);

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
        // The hand stays a valid source during the Meta system gesture; step 4 limits what it may do
        else if (hands != null && TryReadHand(hands, s, out measure, out raw))
        {
            source = HandMode == HandTrackingMode.Pinch ? GripperInputSource.HandPinch : GripperInputSource.HandGrasp;
        }

        Source = source;
        Measure = measure;

        if (source == GripperInputSource.None)
        {
            // Hold the last output: a hand leaving the cameras' view must not open the gripper.
            // IsEngaged is kept, so a flicker shorter than the grace period resumes directly.
            // (When the Meta menu opens, the app loses input focus and the hands end up here too.)
            Target = float.NaN;
            SystemHold = SystemGestureHold.None;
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

        // 4. Meta system gesture on the hand that owns the Meta menu: the pinch that opens the menu
        //    (or recenters when held) must not move the gripper
        var hold = SystemGestureHold.None;
        if (s.guardSystemGesture && source != GripperInputSource.Controller && SystemGestureActive && OwnsSystemMenu)
        {
            if (source == GripperInputSource.HandPinch)
                hold = SystemGestureHold.OpenOnly;  // the menu pinch is a closing pinch: block closing as soon as the palm turns
            else if ((aimFlags & MetaAimFlags.IndexPinching) != 0)
                hold = SystemGestureHold.Frozen;    // a fist is fine; only the registered menu pinch is held
        }
        SystemHold = hold;

        // 5. Takeover and rate limit
        if (!HasValue)
        {
            // The very first value must not come from a menu pinch
            if (hold != SystemGestureHold.None)
            {
                Remember(source, hold, time);
                return;
            }
            HasValue = true;
            Output = target;
            IsEngaged = true;
            FrankaClosed = Output >= 0.5f;
        }
        else if (!continuing || (lastValidHold != SystemGestureHold.None && hold == SystemGestureHold.None))
        {
            // New source, or the system gesture just ended: the input may have moved away from the held output
            IsEngaged = !s.catchOnSourceChange || Mathf.Abs(target - Output) <= s.catchTolerance;
            catchSign = Mathf.Sign(target - Output);
        }
        else if (!IsEngaged
                 && (Mathf.Abs(target - Output) <= s.catchTolerance || Mathf.Sign(target - Output) != catchSign))
        {
            // Close enough to, or moved across, the held value
            IsEngaged = true;
        }

        if (IsEngaged && hold != SystemGestureHold.Frozen)
        {
            float next = Mathf.MoveTowards(Output, target, s.maxRatePerSecond * deltaTime);
            Output = hold == SystemGestureHold.OpenOnly ? Mathf.Min(next, Output) : next;
        }

        // 6. Franka Hand: only flip when the closure crosses a threshold (latch: wide band, hold: release on
        //    loosening). Computed for both gripper types, so switching the type never starts from a stale state.
        if (Output >= s.frankaCloseThreshold)
            FrankaClosed = true;
        else if (Output <= s.FrankaReleaseThreshold(FrankaMode))
            FrankaClosed = false;

        Remember(source, hold, time);
    }

    private void Remember(GripperInputSource source, SystemGestureHold hold, float time)
    {
        lastValidSource = source;
        lastValidHold = hold;
        lastValidTime = time;
    }

    // Same rule as the XRI MetaSystemGestureDetector sample: the gesture starts when the palm faces the headset
    // and ends when the aim is valid again (hand turned away) or, once the palm has turned, the pinch is released
    private void UpdateSystemGesture(MetaAimFlags flags)
    {
        if ((flags & MetaAimFlags.DominantHand) != 0)
            systemMenuHand = Handedness;

        if ((flags & (MetaAimFlags.SystemGesture | MetaAimFlags.MenuPressed)) != 0)
            SystemGestureActive = true;
        else if ((flags & MetaAimFlags.Valid) != 0)
            SystemGestureActive = false;
        else
            SystemGestureActive = SystemGestureActive && (flags & MetaAimFlags.IndexPinching) != 0;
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

    // Meta Hand Tracking Aim flags of this hand (None if unavailable); also updates MetaPinchStrength
    private MetaAimFlags ReadMetaAim()
    {
        MetaPinchStrength = float.NaN;
        MetaAimHand aim = Handedness == Handedness.Left ? MetaAimHand.left : MetaAimHand.right;
        if (aim == null || !aim.added)
            return MetaAimFlags.None;

        var flags = (MetaAimFlags)aim.aimFlags.ReadValue();
        if ((flags & MetaAimFlags.Computed) != 0)
            MetaPinchStrength = aim.pinchStrengthIndex.ReadValue();
        return flags;
    }
}
