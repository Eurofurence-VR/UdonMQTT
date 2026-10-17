// UdonMQTT example: publishing.
// Developed by Cyrie. MIT licensed, see LICENSE in the package root.
//
// A press replicates to every player, and on the one authorized client it
// publishes a TS2 record. Publishing consumes no connection slot, so this
// script has no connectionID, no mqttData and no receive path at all.
//
// Wire format, topic udonmqtt/examples/button, retained:
//   e[buttonID],[state]      state 1 = on, 0 = off
// One unframed record per message, no terminator, no length prefix.

using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
[DefaultExecutionOrder(9999)]
public class UdonMQTTExampleButton : UdonSharpBehaviour
{
    [SerializeField, Tooltip("The UdonMQTT Manager in the scene. Leave empty to run as a plain networked button.")]
    private UdonMQTTManager mqttManager;
    [SerializeField, Tooltip("Topic this button publishes to")]
    private string mqttTopic = "udonmqtt/examples/button";
    [SerializeField, Tooltip("Identifies this button in the payload when several share a topic")]
    private int buttonID = 0;
    [SerializeField, Tooltip("Publish a 0 release shortly after every press instead of toggling")]
    private bool momentary = false;
    [SerializeField, Tooltip("Delay before the release record when momentary")]
    private float releaseDelaySeconds = 0.5f;
    [SerializeField, Tooltip("Minimum time between accepted presses")]
    private float cooldownSeconds = 0.5f;
    [SerializeField]
    private Color onColor = new Color(0.2f, 0.9f, 0.3f);
    [SerializeField]
    private Color offColor = new Color(0.35f, 0.08f, 0.08f);
    [SerializeField, Tooltip("Log every outgoing payload")]
    private bool debugMode = false;

    [UdonSynced] private bool _syncedState;
    private bool _state;
    private float _nextPressTime;
    private Renderer _renderer;
    private MaterialPropertyBlock _mpb;
    private bool _diagnosed;

    public bool State => _state;

    void Start()
    {
        _renderer = GetComponent<Renderer>();
        _mpb = new MaterialPropertyBlock();
    }

    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (player.isLocal)
        {
            _u_ApplyTint();
            _u_Diagnose();
        }
    }

    public override void Interact()
    {
        _u_Press();
    }

    private void _u_Press()
    {
        if (Time.time >= _nextPressTime)
        {
            _nextPressTime = Time.time + cooldownSeconds;
            bool next = momentary ? true : !_state;

            // Target All rather than Others so the local client runs the same
            // receive path everyone else does, which also makes it testable in
            // ClientSim where Others delivers nothing.
            if (Networking.IsClogged) { }
            else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.All, nameof(ReceiveButtonState), next);

            if (momentary) SendCustomEventDelayedSeconds(nameof(_u_SendRelease), releaseDelaySeconds);
        }
    }

    public void _u_SendRelease()
    {
        if (Networking.IsClogged) { }
        else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.All, nameof(ReceiveButtonState), false);
    }

    [NetworkCallable(maxEventsPerSecond: 10)]
    public void ReceiveButtonState(bool on)
    {
        _state = on;
        _u_ApplyTint();

        if (Networking.IsOwner(Networking.LocalPlayer, gameObject))
        {
            _syncedState = on;
            RequestSerialization();
        }

        _u_Publish();
    }

    public override void OnDeserialization()
    {
        _state = _syncedState;
        _u_ApplyTint();
    }

    private void _u_Publish()
    {
        if (mqttManager != null)
        {
            string payload = "e" + buttonID + (_state ? ",1" : ",0");
            bool sent = mqttManager._u_MQTTPublish(mqttTopic, payload, true);
            if (debugMode) Debug.Log("[MQTTExampleButton] " + mqttTopic + " <- " + payload + (sent ? " (sent)" : " (not authorized or offline)"));
        }
    }

    private void _u_ApplyTint()
    {
        if (_renderer != null)
        {
            _renderer.GetPropertyBlock(_mpb);
            _mpb.SetColor("_Color", _state ? onColor : offColor);
            _renderer.SetPropertyBlock(_mpb);
        }
    }

    // One line, once, naming the reason nothing will reach the broker.
    private void _u_Diagnose()
    {
        if (_diagnosed) { }
        else
        {
            _diagnosed = true;
            if (mqttManager == null)
                Debug.Log("[MQTTExampleButton] No UdonMQTT Manager assigned. Running as a plain networked button.");
            else if (mqttManager.HasSecurityManager)
                Debug.Log("[MQTTExampleButton] A UdonMQTT Security Manager picks the one ingress client; this client is " + (mqttManager.IsAuthorized ? "it right now." : "not it (yet). Presses still replicate, the ingress client publishes."));
            else if (mqttManager.gameObject.activeInHierarchy) { }
            else
                Debug.Log("[MQTTExampleButton] The UdonMQTT Manager disabled itself because your display name is not in its whitelistedUsers array. Presses still replicate, nothing reaches the broker.");
        }
    }

#if UNITY_EDITOR
    public void _EDITOR_TEST()
    {
        if (_mpb == null) _mpb = new MaterialPropertyBlock();
        if (_renderer == null) _renderer = GetComponent<Renderer>();

        bool before = _state;
        ReceiveButtonState(true);
        Debug.Log("[MQTTExampleButton] _EDITOR_TEST on  -> e" + buttonID + ",1");
        ReceiveButtonState(false);
        Debug.Log("[MQTTExampleButton] _EDITOR_TEST off -> e" + buttonID + ",0");
        ReceiveButtonState(before);
        Debug.Log("[MQTTExampleButton] _EDITOR_TEST done, state restored to " + before);
    }
#endif
}
