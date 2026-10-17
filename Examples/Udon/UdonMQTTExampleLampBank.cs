// UdonMQTT example: subscribing.
// Developed by Cyrie. MIT licensed, see LICENSE in the package root.
//
// Subscribing holds one connection slot and receives on _u_MQTTDataReceived.
// Only the authorized client receives MQTT at all, so it relays what arrived
// to everyone else. One message can set the whole bank, which is the reason
// this demo uses TB2 rather than TS2.
//
// Security (2.2): the relay is a network event any client could send, so every
// receiver asks the manager whether NetworkCalling.CallingPlayer is the active
// ingress (mqttManager._u_IsIngressPlayer) and drops the event otherwise. The
// sender applies the container locally and relays to Others, so the check never
// has to pass for the local client itself.
//
// Wire format, topic udonmqtt/examples/lamps. A container is any number of
// records concatenated, each terminated by a semicolon:
//   l[index],[state];              state 1 = on, 0 = off
//   c[index],[r],[g],[b];          channels 0..255, sets that lamp on colour
//   n[index],[len]:[label];        len = label.Length in UTF-16 units
// Example: l0,1;c0,0,255,64;l1,1;n0,15:Lamp Bank, Left;l2,0;l3,1;

using System;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
[DefaultExecutionOrder(9999)]
public class UdonMQTTExampleLampBank : UdonSharpBehaviour
{
    [SerializeField, Tooltip("The UdonMQTT Manager in the scene. Required, this demo is receive only.")]
    private UdonMQTTManager mqttManager;
    [SerializeField, Tooltip("Topic this bank subscribes to")]
    private string mqttTopic = "udonmqtt/examples/lamps";
    [SerializeField, Tooltip("Connection slot 0..254. The examples use 100, change it if you need that slot.")]
    private int connectionID = 100;
    [SerializeField, Tooltip("One renderer per lamp, in index order. Leave empty to use the child renderers in hierarchy order.")]
    private Renderer[] lampRenderers;
    [SerializeField, Tooltip("Shown before anything has ever been received")]
    private Color unknownColor = new Color(0.32f, 0.32f, 0.34f);
    [SerializeField]
    private Color defaultOnColor = new Color(1f, 0.85f, 0.4f);
    [SerializeField]
    private Color offColor = new Color(0.12f, 0.12f, 0.13f);
    [SerializeField, Tooltip("Seconds between subscribe attempts")]
    private float subscribeRetrySeconds = 10f;
    [SerializeField, Tooltip("Attempts before giving up (only attempts made while this client IS the authorized one count). The loop stops immediately on success or when this client can never be authorized.")]
    private int maxSubscribeAttempts = 30;
    [SerializeField, Tooltip("Log every received container and each parsed record")]
    private bool debugMode = false;

    [NonSerialized, HideInInspector] public string mqttData = "";

    private int[] _lampState;
    private Color[] _lampOnColor;
    private MaterialPropertyBlock _mpb;
    private bool _subscribed;
    private bool _terminateSubscribeLoop;
    private bool _subscribeLoopArmed;
    private int _subscribeAttempts;
    private bool _gaveUpLogged;

    void Start()
    {
        _mpb = new MaterialPropertyBlock();
        _u_EnsureArrays();
    }

    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (player.isLocal)
        {
            _u_EnsureArrays();
            _u_ApplyAllTints();
            _u_StartSubscribeLoop();
        }
    }

    private void _u_EnsureArrays()
    {
        // Unwired prefab: take the child renderers so the demo works on drop-in.
        if (lampRenderers == null || lampRenderers.Length == 0)
            lampRenderers = GetComponentsInChildren<Renderer>();

        int count = lampRenderers == null ? 0 : lampRenderers.Length;
        if (_lampState == null || _lampState.Length != count)
        {
            _lampState = new int[count];
            _lampOnColor = new Color[count];
            for (int i = 0; i < count; i++)
            {
                _lampState[i] = -1;
                _lampOnColor[i] = defaultOnColor;
            }
        }
    }

    // Guarded self rescheduling loop: a terminate flag checked at the top and
    // an armed guard so a second start cannot double the tick rate.
    private void _u_StartSubscribeLoop()
    {
        if (_subscribeLoopArmed) { }
        else
        {
            _subscribeLoopArmed = true;
            _terminateSubscribeLoop = false;
            SendCustomEventDelayedFrames(nameof(_u_SubscribeTick), 1);
        }
    }

    public void _u_SubscribeTick()
    {
        _subscribeLoopArmed = false;
        if (_terminateSubscribeLoop) { }
        else if (_subscribed) { }
        else if (mqttManager == null)
        {
            _terminateSubscribeLoop = true;
            Debug.Log("[MQTTExampleLampBank] No UdonMQTT Manager assigned, nothing to subscribe to.");
        }
        else if (mqttManager.gameObject.activeInHierarchy) { }
        else
        {
            // Without a security manager the manager disables itself for every
            // non authorized player, so this client can never subscribe. Stop
            // rather than tick forever.
            _terminateSubscribeLoop = true;
            if (debugMode) Debug.Log("[MQTTExampleLampBank] Not the authorized client, waiting for relayed state instead.");
        }

        if (_terminateSubscribeLoop || _subscribed) { }
        else if (mqttManager.HasSecurityManager && !mqttManager.IsAuthorized)
        {
            // The security manager may hand the ingress role to this client
            // later (the current ingress leaves, a manager chooses us): keep
            // waiting, these ticks do not count as attempts.
            _subscribeLoopArmed = true;
            SendCustomEventDelayedSeconds(nameof(_u_SubscribeTick), subscribeRetrySeconds);
        }
        else
        {
            _subscribeAttempts++;
            if (mqttManager._u_MQTTSubscribe(connectionID, mqttTopic, this))
            {
                _subscribed = true;
                Debug.Log("[MQTTExampleLampBank] Subscribed to " + mqttTopic + " on slot " + connectionID + ".");
            }
            else if (_subscribeAttempts >= maxSubscribeAttempts)
            {
                _terminateSubscribeLoop = true;
                if (_gaveUpLogged) { }
                else
                {
                    _gaveUpLogged = true;
                    Debug.Log("[MQTTExampleLampBank] Gave up subscribing to " + mqttTopic + " on slot " + connectionID + " after " + _subscribeAttempts + " attempts. Start the helper or the Editor MQTT driver, then re-enter play mode.");
                }
            }
            else
            {
                _subscribeLoopArmed = true;
                SendCustomEventDelayedSeconds(nameof(_u_SubscribeTick), subscribeRetrySeconds);
            }
        }
    }

    public void _u_MQTTSubscribedTopic()
    {
        if (debugMode) Debug.Log("[MQTTExampleLampBank] Broker confirmed the subscription.");
    }

    // Also sent by the manager when this client stops being the ingress: the
    // slot is void, subscribe again once we are authorized again.
    public void _u_MQTTUnsubscribedTopic()
    {
        _subscribed = false;
        _subscribeAttempts = 0;
        _terminateSubscribeLoop = false;
        _u_StartSubscribeLoop();
    }

    public void _u_MQTTResubscribedTopic()
    {
        if (debugMode) Debug.Log("[MQTTExampleLampBank] Resubscribed.");
    }

    // Fires only after a connection was lost and came back, never on first connect.
    public void _u_HelperReconnected()
    {
        _subscribed = false;
        _subscribeAttempts = 0;
        _terminateSubscribeLoop = false;
        _u_StartSubscribeLoop();
    }

    public void _u_MQTTDataReceived()
    {
        string line = mqttData;
        if (debugMode) Debug.Log("[MQTTExampleLampBank] <- " + line);
        _u_ApplyContainer(line);

        // Only this client receives MQTT, so everyone else learns the state
        // here. Others, not All: the local client applied the container above,
        // and the receivers check that the sender is the ingress.
        if (Networking.IsClogged) { }
        else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.Others, nameof(ReceiveLampContainer), line);
    }

    [NetworkCallable(maxEventsPerSecond: 20)]
    public void ReceiveLampContainer(string line)
    {
        // Any client can send this event. Only the active ingress may feed the bank.
        if (mqttManager == null || !mqttManager._u_IsIngressPlayer(NetworkCalling.CallingPlayer))
        {
            if (debugMode) Debug.LogWarning("[MQTTExampleLampBank] Dropped a relay from a player who is not the ingress.");
            return;
        }
        _u_ApplyContainer(line);
    }

    // Walks a TB2 container by position. Never Split: the n record carries text
    // that may contain both commas and semicolons. A malformed record drops the
    // rest of the line rather than throwing.
    private void _u_ApplyContainer(string line)
    {
        _u_EnsureArrays();
        if (string.IsNullOrEmpty(line)) return;

        int pos = 0;
        while (pos < line.Length)
        {
            char tag = line[pos];
            int end;

            if (tag == 'n')
            {
                int comma = line.IndexOf(',', pos + 1);
                if (comma < 0) break;
                int colon = line.IndexOf(':', comma + 1);
                if (colon < 0) break;
                int index = _u_ParseInt(line, pos + 1, comma);
                int len = _u_ParseInt(line, comma + 1, colon);
                if (len < 0 || colon + 1 + len > line.Length) break;
                end = colon + 1 + len;
                if (end >= line.Length || line[end] != ';') break;
                string label = line.Substring(colon + 1, len);
                if (debugMode) Debug.Log("[MQTTExampleLampBank] label[" + index + "] = " + label);
            }
            else
            {
                end = line.IndexOf(';', pos);
                if (end < 0) break;

                if (tag == 'l')
                {
                    int comma = line.IndexOf(',', pos + 1);
                    if (comma < 0 || comma > end) break;
                    int index = _u_ParseInt(line, pos + 1, comma);
                    int state = _u_ParseInt(line, comma + 1, end);
                    if (index >= 0 && index < _lampState.Length && state >= 0)
                    {
                        _lampState[index] = state > 0 ? 1 : 0;
                        _u_ApplyTint(index);
                    }
                }
                else if (tag == 'c')
                {
                    int c1 = line.IndexOf(',', pos + 1);
                    if (c1 < 0 || c1 > end) break;
                    int c2 = line.IndexOf(',', c1 + 1);
                    if (c2 < 0 || c2 > end) break;
                    int c3 = line.IndexOf(',', c2 + 1);
                    if (c3 < 0 || c3 > end) break;
                    int index = _u_ParseInt(line, pos + 1, c1);
                    int r = _u_ParseInt(line, c1 + 1, c2);
                    int g = _u_ParseInt(line, c2 + 1, c3);
                    int b = _u_ParseInt(line, c3 + 1, end);
                    if (index >= 0 && index < _lampOnColor.Length && r >= 0 && g >= 0 && b >= 0)
                    {
                        _lampOnColor[index] = new Color(r / 255f, g / 255f, b / 255f);
                        _u_ApplyTint(index);
                    }
                }
            }

            pos = end + 1;
        }
    }

    // Returns -1 on anything that is not a run of digits.
    private int _u_ParseInt(string s, int start, int endExclusive)
    {
        int value = 0;
        if (start >= endExclusive) return -1;
        for (int i = start; i < endExclusive; i++)
        {
            char c = s[i];
            if (c >= '0' && c <= '9') value = value * 10 + (c - '0');
            else return -1;
        }
        return value;
    }

    private void _u_ApplyAllTints()
    {
        for (int i = 0; i < _lampState.Length; i++) _u_ApplyTint(i);
    }

    private void _u_ApplyTint(int index)
    {
        if (lampRenderers != null && index >= 0 && index < lampRenderers.Length && lampRenderers[index] != null)
        {
            if (_mpb == null) _mpb = new MaterialPropertyBlock();
            Color c = unknownColor;
            if (_lampState[index] == 1) c = _lampOnColor[index];
            else if (_lampState[index] == 0) c = offColor;

            lampRenderers[index].GetPropertyBlock(_mpb);
            _mpb.SetColor("_Color", c);
            lampRenderers[index].SetPropertyBlock(_mpb);
        }
    }

#if UNITY_EDITOR
    public void _EDITOR_TEST()
    {
        if (_mpb == null) _mpb = new MaterialPropertyBlock();
        _u_EnsureArrays();

        _u_ApplyContainer("l0,1;c0,0,255,64;l1,1;n0,15:Lamp Bank, Left;l2,0;l3,1;");
        Debug.Log("[MQTTExampleLampBank] _EDITOR_TEST golden vector applied");

        _u_ApplyContainer("l0,1;c0,255,32,0");
        Debug.Log("[MQTTExampleLampBank] _EDITOR_TEST truncated tail dropped without throwing");

        _u_ApplyContainer("l9,1;lx,1;n0,999:short;");
        Debug.Log("[MQTTExampleLampBank] _EDITOR_TEST out of range, non numeric and overlong length all rejected");

        for (int i = 0; i < _lampState.Length; i++) _lampState[i] = -1;
        _u_ApplyAllTints();
        Debug.Log("[MQTTExampleLampBank] _EDITOR_TEST done, bank reset to unknown");
    }
#endif
}
