using System.Collections;
using System.Collections.Generic;
using Unity.XR.CoreUtils;
using UnityEngine;
using UnityEngine.XR;

// Puts a world-space panel (the ROS connection panel) above the head-locked video quad, so it does not cover the
// video while looking straight ahead. The panel is placed in front of the user along the XR Origin's forward, with
// the bottom of its content just above the video's top edge, and tilted to face the eyes. It is placed once the
// head is tracked (so it adapts to sitting or standing) and again after a recenter (Meta button long press).
[RequireComponent(typeof(RectTransform))]
public class PlaceAboveVideo : MonoBehaviour
{
    [Tooltip("The head-locked video quad (child of the camera). If empty, the object with the ROSStereoSubscriber is used")]
    public Transform videoQuad;
    [Tooltip("Horizontal distance from the eyes to the panel (m)")]
    public float distance = 1.2f;
    [Tooltip("Gap between the video's top edge and the bottom of the panel content (degrees)")]
    public float marginDegrees = 3f;
    [Tooltip("Elevation of the bottom of the panel content above eye level when no video quad is found (degrees)")]
    public float fallbackBottomDegrees = 23f;
    [Tooltip("Place the panel again after a recenter")]
    public bool followRecenter = true;
    [Tooltip("Max time to wait for head tracking before placing anyway (s)")]
    public float trackingTimeout = 3f;

    private readonly List<XRInputSubsystem> inputSubsystems = new List<XRInputSubsystem>();
    private int placeAtFrame = -1;

    void OnEnable()
    {
        SubsystemManager.GetSubsystems(inputSubsystems);
        foreach (XRInputSubsystem subsystem in inputSubsystems)
            subsystem.trackingOriginUpdated += OnTrackingOriginUpdated;
    }

    void OnDisable()
    {
        foreach (XRInputSubsystem subsystem in inputSubsystems)
            subsystem.trackingOriginUpdated -= OnTrackingOriginUpdated;
        inputSubsystems.Clear();
    }

    IEnumerator Start()
    {
        float deadline = Time.unscaledTime + trackingTimeout;
        while (!HeadTracked() && Time.unscaledTime < deadline)
            yield return null;
        yield return null;  // let the tracked pose driver move the camera first
        Place();
    }

    void LateUpdate()
    {
        if (placeAtFrame >= 0 && Time.frameCount >= placeAtFrame)
        {
            placeAtFrame = -1;
            Place();
        }
    }

    private void OnTrackingOriginUpdated(XRInputSubsystem subsystem)
    {
        if (followRecenter)
            placeAtFrame = Time.frameCount + 2;  // the camera pose follows a frame later
    }

    [ContextMenu("Place Now")]
    public void Place()
    {
        Camera cam = Camera.main;
        if (cam == null)
            return;
        Transform eye = cam.transform;

        XROrigin origin = FindFirstObjectByType<XROrigin>();
        Vector3 up = origin != null ? origin.transform.up : Vector3.up;
        Vector3 forward = Vector3.ProjectOnPlane(origin != null ? origin.transform.forward : eye.forward, up).normalized;

        var rect = (RectTransform)transform;
        Bounds content = ContentBounds(rect);  // canvas units, relative to the canvas pivot
        Vector3 scale = rect.lossyScale;
        float halfHeight = content.extents.y * scale.y;

        // Elevation of the content center such that, with the panel facing the eyes, its bottom edge is at `bottom`
        float bottom = BottomDegrees(eye);
        float center = bottom;
        for (int i = 0; i < 5; i++)
        {
            float slant = distance / Mathf.Cos(center * Mathf.Deg2Rad);
            center = bottom + Mathf.Atan(halfHeight / slant) * Mathf.Rad2Deg;
        }
        center = Mathf.Min(center, 75f);

        Vector3 contentCenter = eye.position + forward * distance + up * (distance * Mathf.Tan(center * Mathf.Deg2Rad));
        Quaternion rotation = Quaternion.LookRotation(contentCenter - eye.position, up);
        rect.rotation = rotation;
        rect.position = contentCenter - rotation * Vector3.Scale(content.center, scale);
    }

    // Angle above the line of sight where the panel content may start: the video's top edge plus the margin
    private float BottomDegrees(Transform eye)
    {
        if (videoQuad == null)
        {
            var video = FindFirstObjectByType<ROSStereoSubscriber>();
            if (video != null)
                videoQuad = video.transform;
        }
        if (videoQuad == null)
            return fallbackBottomDegrees;

        // Top edge of the 1 x 1 quad mesh, in camera space
        Vector3 top = eye.InverseTransformPoint(videoQuad.TransformPoint(0f, 0.5f, 0f));
        if (top.z <= 0.01f)
            return fallbackBottomDegrees;
        return Mathf.Atan2(top.y, top.z) * Mathf.Rad2Deg + marginDegrees;
    }

    // Union of the visible children: the canvas itself is larger than its content and has no background
    private static Bounds ContentBounds(RectTransform root)
    {
        bool any = false;
        var bounds = new Bounds();
        foreach (Transform child in root)
        {
            if (!child.gameObject.activeSelf || !(child is RectTransform))
                continue;
            Bounds b = RectTransformUtility.CalculateRelativeRectTransformBounds(root, child);
            if (any)
            {
                bounds.Encapsulate(b);
            }
            else
            {
                bounds = b;
                any = true;
            }
        }
        return any ? bounds : new Bounds(root.rect.center, root.rect.size);
    }

    private static bool HeadTracked()
    {
        InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
        return head.isValid && head.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked) && tracked;
    }
}
