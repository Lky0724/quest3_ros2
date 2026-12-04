using UnityEngine;
using TMPro; // 使用 TextMeshPro UI
using UnityEngine.UI;
using Unity.Robotics.ROSTCPConnector;

public class DynamicROSConnection : MonoBehaviour
{
    [Header("UI Elements")]
    public TMP_InputField ipInputField; // 拖入你的输入框
    public Button connectButton;        // 拖入你的按钮
    [Tooltip("Optional. If empty, a copy of the connect button labeled \"Disconnect\" is created next to it.")]
    public Button disconnectButton;

    [Header("ROS Connections")]
    [Tooltip("ROSConnection for the image/video endpoint (e.g. port 10000).")]
    public ROSConnection imageConnection;
    [Tooltip("ROSConnection for the head-control endpoint (e.g. port 10001).")]
    public ROSConnection controlConnection;

    private void Start()
    {
        // 1. 读取上次保存的 IP 地址（第一次运行默认是 192.168.1.xxx 方便修改）
        string savedIP = PlayerPrefs.GetString("LastROSIP", "192.168.");
        ipInputField.text = savedIP;

        // 2. 给按钮绑定点击事件
        connectButton.onClick.AddListener(OnConnectButtonClicked);

        // 3. 断开按钮：没有在 Inspector 中指定时，复制连接按钮放在它右边
        if (disconnectButton == null)
            disconnectButton = CreateDisconnectButton();
        disconnectButton.onClick.AddListener(OnDisconnectButtonClicked);
    }

    private void Update()
    {
        // 只有在连接（或正在尝试连接）时断开按钮才可点
        disconnectButton.interactable = IsConnecting(imageConnection) || IsConnecting(controlConnection);
    }

    private void OnDisconnectButtonClicked()
    {
        // 先关掉夹爪遥操作：下次连接后必须在面板上重新打开，重连不会让夹爪自己动起来
        var gripperTeleop = FindFirstObjectByType<GripperTeleopPublisher>();
        if (gripperTeleop != null)
            gripperTeleop.SetTeleopEnabled(false);

        Disconnect(imageConnection);
        Disconnect(controlConnection);
    }

    private static void Disconnect(ROSConnection ros)
    {
        if (ros == null || !ros.HasConnectionThread)
            return;
        Debug.Log($"Disconnecting {ros.name} from ROS");
        ros.Disconnect();
    }

    private static bool IsConnecting(ROSConnection ros)
    {
        return ros != null && ros.HasConnectionThread;
    }

    private Button CreateDisconnectButton()
    {
        var connectRect = (RectTransform)connectButton.transform;
        GameObject copy = Instantiate(connectButton.gameObject, connectRect.parent);
        copy.name = "Disconnect Button";

        var button = copy.GetComponent<Button>();
        button.onClick = new Button.ButtonClickedEvent();  // don't inherit the connect button's listeners
        if (button.targetGraphic != null)
            button.targetGraphic.color = new Color(1f, 0.6f, 0.6f);
        var label = copy.GetComponentInChildren<TMP_Text>();
        if (label != null)
            label.text = "Disconnect";

        // Side by side, centered where the connect button was
        float offset = connectRect.rect.width * 0.5f + 10f;
        Vector2 center = connectRect.anchoredPosition;
        connectRect.anchoredPosition = center + Vector2.left * offset;
        ((RectTransform)copy.transform).anchoredPosition = center + Vector2.right * offset;
        return button;
    }

    private void OnConnectButtonClicked()
    {
        string targetIP = ipInputField.text.Trim();

        // 检查输入是否为空
        if (string.IsNullOrEmpty(targetIP))
        {
            Debug.LogWarning("IP Address cannot be empty!");
            return;
        }

        // 保存这次输入的 IP，下次打开应用直接读取
        PlayerPrefs.SetString("LastROSIP", targetIP);
        PlayerPrefs.Save();

        // 两个连接共用同一个机器人 IP，但各自保留自己在 Inspector 中配置的端口
        Reconnect(imageConnection, targetIP);
        Reconnect(controlConnection, targetIP);
    }

    private void Reconnect(ROSConnection ros, string targetIP)
    {
        if (ros == null)
        {
            Debug.LogWarning("DynamicROSConnection: a ROSConnection reference is not assigned in the Inspector.");
            return;
        }

        // 断开现有的连接（防止它还在尝试连接之前的错误 IP）
        ros.Disconnect();

        Debug.Log($"Attempting to connect {ros.name} to ROS at {targetIP}:{ros.RosPort}");

        // 使用新 IP、原有端口重新发起连接
        ros.Connect(targetIP, ros.RosPort);
    }
}