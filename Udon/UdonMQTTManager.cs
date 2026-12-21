using System;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Data;

// UdonMQTT Manager: the modem between the world and the broker (log egress, TB2 records from the MIDI ingress).
// Nothing in this behaviour runs per frame: MIDI events arrive as callbacks, a delayed event steps the keepalive.
// Authorization: the whitelisted player(s) - or, with a UdonMQTT Security Manager assigned, the ONE player it
// names as the active ingress - run the bridge; everyone else's manager stays idle. See README.md.
[
    UdonBehaviourSyncMode(BehaviourSyncMode.None),
    DefaultExecutionOrder(-9000), // Ensure this runs before the MQTT Object scripts
]
public class UdonMQTTManager : UdonSharpBehaviour
{
    const int MAX_ACTIVE_CONNECTIONS = 256;
    const int MAX_USABLE_CONNECTIONS = 255;
    const float PING_INTERVAL_SECONDS = 10f;
    // Pong timeout in game time (the keepalive sums Time.time steps). It leaves wide slack for a pong
    // that waits behind a line, a MIDI query or a frame time hike.
    const float PONG_TIMEOUT_SECONDS = 15f;
    const string DATA_PREFIX = "[UdonMQTT]";
    const string LOG_PREFIX = "[UdonMQTTInfo]";

    // TB2 wire format limits (must match the bridge)
    const int MAX_RECORDS_PER_LINE = 64;    // armor; bridge default is 16
    const int MAX_PAYLOAD_UNITS = 4096;     // payload length in UTF-16 code units
    const int MAX_KEY_UNITS = 256;          // connection key length bound

    // Connections management
    UdonSharpBehaviour[] connectionRequesters;
    string connectionKey = "";
    bool[] connectionIsMQTT;

    // TB2 observability. Public so editor tooling can read them; never serialized.
    [NonSerialized] public int _linesCorrupt = 0;       // lines dropped at decode or parse stage
    [NonSerialized] public int _recordsParsed = 0;      // valid records consumed (incl. records for empty slots)
    [NonSerialized] public int _dbgLastConnId = -1;     // last data record's connection ID
    [NonSerialized] public string _dbgLastPayload = ""; // last data record's payload

    // Status information
    private bool online = false;
    public bool Online { get { return online; } }
    private bool _lastOnline = false;
    private bool connectionLost = false;
    private char[] _logArgControls;
    private string[] _logArgControlStrings;
    private string[] _logArgControlEscapes;
    private string managerTopic; // presence topic: <managerTopicPrefix>/<managerWorldId>/<md5(display name)>, published to only

    // Keepalive
    float secondsSinceLastPing = 0;
    bool awaitingPong;
    float secondsSinceAwaitingPong = 0;

    [SerializeField, Tooltip("First part of the presence topic <prefix>/<managerWorldId>/<md5(display name)>. Must lie under the bridge's BaseTopic.")]
    private string managerTopicPrefix = "udonmqtt/manager";
    [SerializeField, Tooltip("Name of this world or deployment (e.g. 'ef2026'): second part of the presence topic and the managerWorldId field of its payload, so presence consumers can tell worlds apart. Only the world uses it. No spaces or '/'.")]
    public string managerWorldId = "ef2026";
    private bool authorized = false; // Used to check if the user is authorized to use the MQTT manager
    private bool keyExchangeDone = false; // Used to check if the first key exchange has been done
    [SerializeField, Tooltip("Activate debug logging")]
    private bool debugMode = false; // Set to true to enable debug logs
    [SerializeField, Tooltip("Player names whose client may be the MQTT bridge. Ships empty (2.3): list your own bridge account here or on the Security Manager, which can also take names in-world.")]
    private string[] whitelistedUsers = new string[0];
    [SerializeField, Tooltip("Optional (2.2). The UdonMQTT Security Manager decides which ONE whitelisted player is the active ingress and lets the instance owner (and whitelisted masters, if enabled) change that in-world. Without it every whitelisted player's client is authorized at once, as before.")]
    private UdonMQTTSecurityManager securityManager;

    // <summary>
    // True while this client is the active MQTT ingress (the bridge). Consumers poll it: with a security
    // manager the role can move between clients at runtime.
    // </summary>
    public bool IsAuthorized { get { return authorized; } }
    public bool HasSecurityManager { get { return securityManager != null; } }

    // <summary>
    // Returns true if the given display name is in the whitelisted users list. Names are compared trimmed and
    // with VRChat's "." -> U+2024 sanitizer undone, so a name copied from the website matches the one the
    // client reports.
    // </summary>
    private bool IsUserWhitelisted(string displayName)
    {
        if (whitelistedUsers == null || displayName == null) return false;
        string n = displayName.Trim().Replace("․", ".");
        if (n.Length == 0) return false;
        for (int i = 0; i < whitelistedUsers.Length; i++)
        {
            string w = whitelistedUsers[i];
            if (w != null && w.Trim().Replace("․", ".") == n) return true;
        }
        return false;
    }

    // <summary>
    // The whitelist, for the security manager (its ingress candidates when its own list is empty) and for panels.
    // </summary>
    public bool _u_IsWhitelisted(string displayName)
    {
        return IsUserWhitelisted(displayName);
    }
    public int _u_WhitelistCount()
    {
        return whitelistedUsers != null ? whitelistedUsers.Length : 0;
    }
    public string _u_WhitelistAt(int index)
    {
        return (whitelistedUsers != null && index >= 0 && index < whitelistedUsers.Length && whitelistedUsers[index] != null) ? whitelistedUsers[index] : "";
    }

#if UNITY_EDITOR
    // Editor injection bridge (works via UdonBehaviour SetProgramVariable + SendCustomEvent):
    // _editorInjectedLine feeds a decoded container into the record parser.
    [NonSerialized] public string _editorInjectedLine;

    [NonSerialized] public bool  editorOnline;
    [NonSerialized] public bool  editorAuthorized;
    [NonSerialized] public bool  editorKeyExchangeDone;
    [NonSerialized] public bool  editorConnectionLost;
    [NonSerialized] public bool  editorAwaitingPong;
    [NonSerialized] public float editorSecondsSinceLastPing;
    [NonSerialized] public float editorSecondsSinceAwaitingPong;

    // <summary>
    // Copies internal runtime state into public editor-visible fields so the custom inspector can read them.
    // </summary>
    public void _u_EditorRefreshState()
    {
        editorOnline                  = online;
        editorAuthorized              = authorized;
        editorKeyExchangeDone         = keyExchangeDone;
        editorConnectionLost          = connectionLost;
        editorAwaitingPong            = awaitingPong;
        editorSecondsSinceLastPing    = secondsSinceLastPing;
        editorSecondsSinceAwaitingPong = secondsSinceAwaitingPong;
    }

    // <summary>
    // Injects a decoded TB2 container (record parser level), then clears it.
    // Allows editor tooling to test the record parser without a real connection.
    // </summary>
    public void _u_EditorConsumeInjectedLine()
    {
        if (_editorInjectedLine != null && _editorInjectedLine.Length != 0)
        {
            _u_Initialize();
            _u_DispatchLine(_editorInjectedLine);
            _editorInjectedLine = "";
        }
    }


#endif

    // <summary>
    // Allocates the connection tables exactly once.
    // Safe to call repeatedly; editor injection may run before Start() on an inactive object.
    // </summary>
    private void _u_Initialize()
    {
        if (connectionRequesters == null)
        {
            connectionRequesters = new UdonSharpBehaviour[MAX_ACTIVE_CONNECTIONS];
            connectionIsMQTT = new bool[MAX_ACTIVE_CONNECTIONS];
        }
    }

    // <summary>
    // Called when the script is loaded.
    // This is used to initialize the connection data arrays and reset the state of the helper.
    // </summary>
    void Start()
    {
        _u_Initialize();

        if (securityManager != null)
        {
            // the security manager picks ONE ingress client and tells us (_u_SecurityChanged) whenever that moves
            securityManager._u_RegisterManager(this);
            _u_SetAuthorized(securityManager._u_IsLocalIngress());
        }
        else if (Networking.LocalPlayer != null && IsUserWhitelisted(Networking.LocalPlayer.displayName))
        {
            _u_SetAuthorized(true);
        }
    }

    // <summary>
    // The local client becomes the ingress (RESET so the bridge starts a session, ping at once) or stops being
    // it (offline status, RESET, the subscribers' slots are void: each gets _u_MQTTUnsubscribedTopic and must
    // subscribe again once this client is authorized again).
    // </summary>
    private void _u_SetAuthorized(bool on)
    {
        if (on == authorized) return;
        if (on)
        {
            authorized = true;
            Debug.Log(DATA_PREFIX + " RESET");
            if (Networking.LocalPlayer != null)
                managerTopic = managerTopicPrefix + "/" + managerWorldId + "/" + _u_MD5Hash(Networking.LocalPlayer.displayName);
            secondsSinceLastPing = PING_INTERVAL_SECONDS;   // ping on the next keepalive step
            awaitingPong = false;
            secondsSinceAwaitingPong = 0;
            if (debugMode) Debug.Log(LOG_PREFIX + " This client is the MQTT ingress now.");
        }
        else
        {
            if (online) _u_PublishOffline();
            Debug.Log(DATA_PREFIX + " RESET");
            authorized = false;
            online = false;
            _lastOnline = false;
            keyExchangeDone = false;
            connectionLost = false;
            awaitingPong = false;
            secondsSinceAwaitingPong = 0;
            connectionKey = "";
            for (int i = 0; i < MAX_USABLE_CONNECTIONS; i++)
            {
                UdonSharpBehaviour requester = connectionRequesters[i];
                if (requester == null) continue;
                connectionRequesters[i] = null;
                connectionIsMQTT[i] = false;
                requester.SendCustomEvent("_u_MQTTUnsubscribedTopic");
            }
            if (debugMode) Debug.Log(LOG_PREFIX + " This client is no longer the MQTT ingress.");
        }
    }

    // <summary>
    // Called by the security manager whenever the ingress role may have moved.
    // </summary>
    public void _u_SecurityChanged()
    {
        if (securityManager == null) return;
        _u_SetAuthorized(securityManager._u_IsLocalIngress());
    }

    // <summary>
    // For consumers that relay received MQTT data to the other players: is this player the active ingress?
    // Receivers call it with NetworkCalling.CallingPlayer and drop the event otherwise. Without a security
    // manager every whitelisted player counts (every one of them is a bridge then).
    // </summary>
    public bool _u_IsIngressPlayer(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player)) return false;
        if (securityManager != null) return securityManager._u_IsIngressPlayer(player);
        return IsUserWhitelisted(player.displayName);
    }

    public UdonMQTTSecurityManager _u_GetSecurityManager()
    {
        return securityManager;
    }

    private void _u_PublishOffline()
    {
        _u_MQTTPublish(managerTopic, "{\"status\":\"offline\",\"managerWorldId\":\"" + managerWorldId + "\",\"time\":\"" + System.DateTime.Now.ToString("HH:mm:ss") + "\"}", false);
    }
    // <summary>
    // Logs a RESET signal when the script is destroyed, so the helper program knows the session ended.
    // </summary>
    void OnDestroy()
    {
        if (authorized){
            Debug.Log(DATA_PREFIX + " RESET");
        }
    }
    // <summary>
    // Checks if the player is authorized upon joining the instance and sets the Owner
    //  or deactivates the object otherwise. With a security manager the object stays active for everyone:
    //  the ingress role can move to this client later.
    // </summary>
    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (!player.isLocal) return;
        if (authorized)
        {
            Networking.SetOwner(Networking.LocalPlayer, this.gameObject); // Set ownership to the local player if authorized
        }
        else if (securityManager == null)
        {
            this.gameObject.SetActive(false); // Disable the object if the user is not authorized
        }
    }
    // <summary>
    // Sets the status display to offline and not ready when the local authorized player leaves.
    // </summary>
    public override void OnPlayerLeft(VRCPlayerApi player)
    {
        if (player.isLocal)
        {
            if (authorized) _u_PublishOffline();
        }
    }

    // <summary>
    // Handles a received connection key (TB2 'k' record) — the helper's pong and key rotation.
    // Latches the key, marks online, and notifies the connections when a lost helper comes
    // back or a new helper session takes over. Helper keys read "<session>-<key>": rotations
    // keep the session part, a restarted helper brings a new one and has none of the old
    // subscriptions, so the connections subscribe again although no pong was missed.
    // </summary>
    private void _u_HandleKey(string newConnectionKey)
    {
        bool newSession = false;
        if (connectionKey != newConnectionKey)
        {
            newSession = keyExchangeDone && _u_KeySession(newConnectionKey) != _u_KeySession(connectionKey);
            connectionKey = newConnectionKey;
            keyExchangeDone = true;
            if (debugMode) Debug.Log(LOG_PREFIX + " New key received: " + connectionKey);
        }

        if (online == false)
        {
            online = true;
            _u_AnnounceOnline();
            if (debugMode) Debug.Log(LOG_PREFIX + " Pong received. We are now online.");

            if (connectionLost)
            {
                if (debugMode) Debug.Log(LOG_PREFIX + " Recovering from lost connection.");
                connectionLost = false;
                _u_NotifyHelperReconnected();
            }
        }
        else if (newSession)
        {
            if (debugMode) Debug.Log(LOG_PREFIX + " New helper session: the connections subscribe again.");
            _u_AnnounceOnline();
            _u_NotifyHelperReconnected();
        }

        awaitingPong = false;
        secondsSinceAwaitingPong = 0;
    }

    // The text before the first '-' of a connection key; empty for a helper that sends untagged keys.
    private string _u_KeySession(string key)
    {
        if (key == null) return "";
        int dash = key.IndexOf('-');
        return dash > 0 ? key.Substring(0, dash) : "";
    }

    // ONLINE for the helper's log tail, plus the status JSON so the helper app always sees the
    // current session. Same topic and payload shape as the offline notice in OnPlayerLeft.
    // Cold path (once per online transition or helper session) - JSON here is fine.
    private void _u_AnnounceOnline()
    {
        Debug.Log(DATA_PREFIX + " ONLINE");
        // LocalPlayer null-guard: editor injection can reach this without a player.
        if (Networking.LocalPlayer == null) return;
        DataDictionary status = new DataDictionary();
        status["status"] = "online";
        status["managerWorldId"] = managerWorldId;
        status["time"] = System.DateTime.Now.ToString("HH:mm:ss");

        if (VRCJson.TrySerializeToJson(status, JsonExportType.Minify, out DataToken statusResult))
        {
            _u_MQTTPublish(managerTopic, statusResult.String, false);
        }
    }

    private void _u_NotifyHelperReconnected()
    {
        for (int i = 0; i < MAX_USABLE_CONNECTIONS; i++)
        {
            if (connectionRequesters[i] != null)
                connectionRequesters[i].SendCustomEventDelayedSeconds("_u_HelperReconnected", 1f);
        }
    }


    // <summary>
    // Feeds one decoded TB2 container from another ingress channel (UdonMQTTMidiIngress) into the record
    // parser. Only the active ingress client accepts it; the underscore keeps it off the network.
    // </summary>
    public void _u_IngestContainer(string container)
    {
        if (!authorized || container == null || container.Length == 0) return;
        _u_Initialize();
        _u_DispatchLine(container);
    }


    // <summary>
    // Walks the TB2 container and dispatches each record:
    //   m<connID>,<len>:<payload>;   data -> requester's _u_MQTTDataReceived
    //   k<len>:<key>;                connection key / pong
    //   s<id>; r<id>; u<id>;         subscribe / resubscribe / unsubscribe acks
    // Every field is bounds-checked before use; the char at the computed record end must
    // be ';' or the rest of the line is dropped and counted. Records validated before a
    // corruption point stay dispatched (commit-as-you-validate; the tail is equivalent
    // to a lost line on this QoS-0 channel). Records for empty slots are consumed and
    // skipped so framing always advances.
    // </summary>
    private void _u_DispatchLine(string line)
    {
        int lineLen = line.Length;
        int pos = 0;
        int records = 0;
        bool ok = true;

        while (ok && pos < lineLen && records < MAX_RECORDS_PER_LINE)
        {
            char tag = line[pos];
            if (tag == 'm')
            {
                ok = false;
                int comma = line.IndexOf(',', pos + 1);
                // First char of each numeric field must be a digit — rejects the sign /
                // leading-whitespace leniency of int.TryParse. (Trailing whitespace inside
                // a multi-digit field would still parse; corruption-only and fail-safe.)
                if (comma > pos + 1 && comma <= pos + 4 && line[pos + 1] >= '0' && line[pos + 1] <= '9') // connID is 1-3 digits
                {
                    int colon = line.IndexOf(':', comma + 1);
                    if (colon > comma + 1 && colon <= comma + 5 && line[comma + 1] >= '0' && line[comma + 1] <= '9') // len is 1-4 digits
                    {
                        int connId;
                        int plen;
                        if (int.TryParse(line.Substring(pos + 1, comma - pos - 1), out connId)
                            && int.TryParse(line.Substring(comma + 1, colon - comma - 1), out plen))
                        {
                            // plen bound BEFORE computing the end index — keeps the add overflow-free
                            if (connId >= 0 && connId < MAX_USABLE_CONNECTIONS && plen >= 0 && plen <= MAX_PAYLOAD_UNITS)
                            {
                                int end = colon + 1 + plen;
                                if (end < lineLen && line[end] == ';')
                                {
                                    string payload = line.Substring(colon + 1, plen);
                                    records++;
                                    _recordsParsed++;
                                    _dbgLastConnId = connId;
                                    _dbgLastPayload = payload;
                                    if (connectionRequesters[connId] != null)
                                    {
                                        connectionRequesters[connId].SetProgramVariable("mqttData", payload);
                                        connectionRequesters[connId].SendCustomEvent("_u_MQTTDataReceived");
                                    }
                                    pos = end + 1;
                                    ok = true;
                                }
                            }
                        }
                    }
                }
            }
            else if (tag == 'k')
            {
                ok = false;
                int colon = line.IndexOf(':', pos + 1);
                if (colon > pos + 1 && colon <= pos + 4 && line[pos + 1] >= '0' && line[pos + 1] <= '9') // key length is 1-3 digits
                {
                    int klen;
                    if (int.TryParse(line.Substring(pos + 1, colon - pos - 1), out klen))
                    {
                        if (klen >= 1 && klen <= MAX_KEY_UNITS)
                        {
                            int end = colon + 1 + klen;
                            if (end < lineLen && line[end] == ';')
                            {
                                records++;
                                _recordsParsed++;
                                _u_HandleKey(line.Substring(colon + 1, klen));
                                pos = end + 1;
                                ok = true;
                            }
                        }
                    }
                }
            }
            else if (tag == 's' || tag == 'r' || tag == 'u')
            {
                ok = false;
                int semi = line.IndexOf(';', pos + 1);
                if (semi > pos + 1 && semi <= pos + 4 && line[pos + 1] >= '0' && line[pos + 1] <= '9') // connID is 1-3 digits
                {
                    int connId;
                    if (int.TryParse(line.Substring(pos + 1, semi - pos - 1), out connId))
                    {
                        if (connId >= 0 && connId < MAX_USABLE_CONNECTIONS)
                        {
                            records++;
                            _recordsParsed++;
                            UdonSharpBehaviour requester = connectionRequesters[connId];
                            if (requester != null)
                            {
                                if (tag == 's') requester.SendCustomEvent("_u_MQTTSubscribedTopic");
                                else if (tag == 'r') requester.SendCustomEvent("_u_MQTTResubscribedTopic");
                                else requester.SendCustomEvent("_u_MQTTUnsubscribedTopic");
                            }
                            pos = semi + 1;
                            ok = true;
                        }
                    }
                }
            }
            else
            {
                ok = false;
            }
        }

        if (ok)
        {
            if (pos < lineLen)
            {
                // Record-cap armor tripped with data remaining — treat as corrupt.
                _linesCorrupt++;
                Debug.Log(DATA_PREFIX + " BADLINE r");
            }
        }
        else
        {
            _linesCorrupt++;
            Debug.Log(DATA_PREFIX + " BADLINE p");
            if (debugMode) Debug.LogError(LOG_PREFIX + " Corrupt record at pos " + pos + " in line: " + line);
        }
    }

    // <summary>
    // Ping/pong keepalive: pings the helper every PING_INTERVAL_SECONDS and marks the connection lost when no
    // pong arrives within PONG_TIMEOUT_SECONDS. Stepped by _u_KeepaliveTick.
    // </summary>
    private void _u_Keepalive(float deltaSeconds)
    {
        if (authorized) {
            secondsSinceLastPing += deltaSeconds;
            if (_lastOnline != online)
            {
                Debug.Log($"{LOG_PREFIX} ONLINE");
                _lastOnline = online;
            }
            if (secondsSinceLastPing > PING_INTERVAL_SECONDS)
            {
                // Ping the helper program using a dedicated command, on a dedicated connection ID.
                Debug.Log(DATA_PREFIX + " PING");
                secondsSinceLastPing = 0;
                awaitingPong = true;
            }

            if (awaitingPong)
            {
                // Wall-clock timeout: VRChat may lag, but the helper never should. If no
                // pong arrives within the window (sized for the longest legal line that
                // can occupy the channel), the connection is considered dead.
                secondsSinceAwaitingPong += deltaSeconds;
                if (secondsSinceAwaitingPong > PONG_TIMEOUT_SECONDS && online)
                {
                    Debug.LogError(LOG_PREFIX + " Pong timeout. We are now offline.");
                    online = false;

                    connectionLost = true;
                }
            }
        }
    }

    const float KEEPALIVE_TICK_SECONDS = 0.5f;
    private float _lastKeepaliveTime = -1f;

    void OnEnable()
    {
        SendCustomEventDelayedSeconds(nameof(_u_KeepaliveTick), KEEPALIVE_TICK_SECONDS);
    }

    // <summary>
    // Steps the keepalive twice a second. Delayed events cannot be cancelled, so a loop that finds another
    // one stepped less than half a tick ago ends itself (a second OnEnable can start a second loop while
    // the first is still pending). Time.time advances by at most Time.maximumDeltaTime per frame, so a long
    // hitch counts as a short step.
    // </summary>
    public void _u_KeepaliveTick()
    {
        float now = Time.time;
        if (_lastKeepaliveTime >= 0f && now - _lastKeepaliveTime < KEEPALIVE_TICK_SECONDS * 0.5f) return;
        float delta = _lastKeepaliveTime >= 0f ? Mathf.Min(now - _lastKeepaliveTime, 1f) : KEEPALIVE_TICK_SECONDS;
        _lastKeepaliveTime = now;
        _u_Keepalive(delta);
        SendCustomEventDelayedSeconds(nameof(_u_KeepaliveTick), KEEPALIVE_TICK_SECONDS);
    }

    // <summary>
    // Publish data to a topic.
    // Retain is a boolean that determines if the data should be retained by the broker.
    // Example log: [UdonMQTT] k7q2-ab12cd34 PUBR test/topic {"state":"on"}
    // Example log: [UdonMQTT] k7q2-ab12cd34 PUB test/topic hello\sworld
    // </summary>
    public bool _u_MQTTPublish(string topic, string data, bool retain)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                string pubType = retain ? " PUBR" : " PUB";
                Debug.Log(DATA_PREFIX + " " + connectionKey + pubType + " " + _u_LogArg(topic) + " " + _u_LogArg(data));
                result = true;
            }
        }
        return result;
    }
    // <summary>
    // Resubscribe connectionID to a different topic.
    // Example log: [UdonMQTT] k7q2-ab12cd34 RESUB 0 test/topic
    // </summary>
    public bool _u_MQTTResubscribe(int connectionID, string topic)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                if (connectionID >= 0 && connectionID < MAX_USABLE_CONNECTIONS && connectionIsMQTT[connectionID])
                {
                    Debug.Log(DATA_PREFIX + " " + connectionKey + " RESUB" + " " + connectionID + " " + _u_LogArg(topic));
                    result = true;
                }
                else Debug.LogError(LOG_PREFIX + " Resubscribe error, connectionID: Argument out of range");
            }
        }
        return result;
    }
    // <summary>
    // Subscribe connectionID to a topic.
    // ID 255 is the helper/key slot and is never subscribable.
    // Example log: [UdonMQTT] k7q2-ab12cd34 SUB 0 test/topic
    // </summary>
    public bool _u_MQTTSubscribe(int connectionID, string topic, UdonSharpBehaviour mqttObject)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                if (connectionID >= 0 && connectionID < MAX_USABLE_CONNECTIONS)
                {
                    // the slot's own requester may subscribe again: that is how consumers recover in
                    // _u_HelperReconnected after the bridge restarted and lost its subscriptions
                    if (connectionRequesters[connectionID] == null || connectionRequesters[connectionID] == mqttObject)
                    {
                        connectionRequesters[connectionID] = mqttObject;
                        connectionIsMQTT[connectionID] = true;
                        Debug.Log(DATA_PREFIX + " " + connectionKey + " SUB" + " " + connectionID + " " + _u_LogArg(topic));
                        result = true;
                    }
                }
                else Debug.LogError(LOG_PREFIX + " Subscribe error, connectionID: Argument out of range");
            }
        }
        return result;
    }
    // <summary>
    // Unsubscribe connectionID from its topic.
    // Example log: [UdonMQTT] k7q2-ab12cd34 UNSUB 0
    // </summary>
    public bool _u_MQTTUnsubscribe(int connectionID, string topic)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                if (connectionID >= 0 && connectionID < MAX_USABLE_CONNECTIONS)
                {
                    if (connectionIsMQTT[connectionID])
                    {
                        Debug.Log(DATA_PREFIX + " " + connectionKey + " UNSUB" + " " + connectionID);

                        // Clear existing data and wait for the full close midi response from the helper program.
                        connectionRequesters[connectionID] = null;
                        connectionIsMQTT[connectionID] = false;
                        result = true;
                    }
                    else Debug.Log(LOG_PREFIX + " Unsubscribe error: Provided connectionID isn't a MQTT connection.");
                }
                else Debug.LogError(LOG_PREFIX + " Unsubscribe error, connectionID: Argument out of range");
            }
        }
        return result;
    }

    // <summary>
    // A command argument as log text: one byte of log per byte of plain text, no space, no control
    // character and nothing any reader takes for a line break (Unicode's mandatory breaks LF, VT, FF,
    // CR, NEL, LS and PS), so one log line carries exactly one command. String.Replace runs
    // natively, unlike a loop over the characters.
    //   \\ backslash   \s space   \n \r \t
    //   \xHH the other C0 controls, DEL and the C1 controls (U+0000..U+00FF)
    //   \u2028 \u2029 line and paragraph separator   \e the empty string
    // Printable characters, Unicode included, stay as they are: VRChat writes its log as UTF-8.
    // </summary>
    private string _u_LogArg(string s)
    {
        if (s == null || s.Length == 0) return "\\e";
        s = s.Replace("\\", "\\\\").Replace(" ", "\\s").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
        if (_logArgControls == null) _u_InitLogArg();
        if (s.IndexOfAny(_logArgControls) >= 0)
        {
            for (int i = 0; i < _logArgControls.Length; i++)
                s = s.Replace(_logArgControlStrings[i], _logArgControlEscapes[i]);
        }
        return s;
    }

    // The characters without a short escape: C0 controls except tab, LF and CR (29), DEL and the C1
    // controls U+007F..U+009F (33), the line and paragraph separators (2).
    private void _u_InitLogArg()
    {
        _logArgControls = new char[64];
        _logArgControlStrings = new string[64];
        _logArgControlEscapes = new string[64];
        int n = 0;
        for (int c = 0; c < 160; c++)
        {
            if ((c >= 32 && c < 127) || c == 9 || c == 10 || c == 13) continue;
            n = _u_AddLogArgEscape(n, c, "\\x" + c.ToString("X2"));
        }
        n = _u_AddLogArgEscape(n, 0x2028, "\\u2028");
        _u_AddLogArgEscape(n, 0x2029, "\\u2029");
    }

    private int _u_AddLogArgEscape(int n, int c, string escape)
    {
        _logArgControls[n] = (char)c;
        _logArgControlStrings[n] = _logArgControls[n].ToString();
        _logArgControlEscapes[n] = escape;
        return n + 1;
    }

    // <summary>
    // Computes the MD5 hash of a UTF-8 encoded string.
    // Returns a lowercase 32-character hex string.
    // Example: _u_MD5Hash("hello") == "5d41402abc4b2a76b9719d911017c592"
    // </summary>
    public string _u_MD5Hash(string input)
    {
        byte[] message = _u_MD5_UTF8GetBytes(input);

        int originalLength = message.Length;
        int paddedLength = ((originalLength + 8) / 64 + 1) * 64;
        byte[] padded = new byte[paddedLength];

        for (int i = 0; i < originalLength; i++)
            padded[i] = message[i];

        padded[originalLength] = 0x80;

        long bitLength = (long)originalLength * 8;
        for (int i = 0; i < 8; i++)
            padded[paddedLength - 8 + i] = (byte)((bitLength >> (i * 8)) & 0xFF);

        uint a0 = 0x67452301u;
        uint b0 = 0xefcdab89u;
        uint c0 = 0x98badcfeu;
        uint d0 = 0x10325476u;

        int[] s = new int[] {
            7, 12, 17, 22,  7, 12, 17, 22,  7, 12, 17, 22,  7, 12, 17, 22,
            5,  9, 14, 20,  5,  9, 14, 20,  5,  9, 14, 20,  5,  9, 14, 20,
            4, 11, 16, 23,  4, 11, 16, 23,  4, 11, 16, 23,  4, 11, 16, 23,
            6, 10, 15, 21,  6, 10, 15, 21,  6, 10, 15, 21,  6, 10, 15, 21
        };

        uint[] K = new uint[] {
            0xd76aa478u, 0xe8c7b756u, 0x242070dbu, 0xc1bdceeeu,
            0xf57c0fafu, 0x4787c62au, 0xa8304613u, 0xfd469501u,
            0x698098d8u, 0x8b44f7afu, 0xffff5bb1u, 0x895cd7beu,
            0x6b901122u, 0xfd987193u, 0xa679438eu, 0x49b40821u,
            0xf61e2562u, 0xc040b340u, 0x265e5a51u, 0xe9b6c7aau,
            0xd62f105du, 0x02441453u, 0xd8a1e681u, 0xe7d3fbc8u,
            0x21e1cde6u, 0xc33707d6u, 0xf4d50d87u, 0x455a14edu,
            0xa9e3e905u, 0xfcefa3f8u, 0x676f02d9u, 0x8d2a4c8au,
            0xfffa3942u, 0x8771f681u, 0x6d9d6122u, 0xfde5380cu,
            0xa4beea44u, 0x4bdecfa9u, 0xf6bb4b60u, 0xbebfbc70u,
            0x289b7ec6u, 0xeaa127fau, 0xd4ef3085u, 0x04881d05u,
            0xd9d4d039u, 0xe6db99e5u, 0x1fa27cf8u, 0xc4ac5665u,
            0xf4292244u, 0x432aff97u, 0xab9423a7u, 0xfc93a039u,
            0x655b59c3u, 0x8f0ccc92u, 0xffeff47du, 0x85845dd1u,
            0x6fa87e4fu, 0xfe2ce6e0u, 0xa3014314u, 0x4e0811a1u,
            0xf7537e82u, 0xbd3af235u, 0x2ad7d2bbu, 0xeb86d391u
        };

        uint[] M = new uint[16];

        for (int chunkStart = 0; chunkStart < paddedLength; chunkStart += 64)
        {
            for (int j = 0; j < 16; j++)
            {
                int o = chunkStart + j * 4;
                M[j] = (uint)padded[o]
                     | ((uint)padded[o + 1] << 8)
                     | ((uint)padded[o + 2] << 16)
                     | ((uint)padded[o + 3] << 24);
            }

            uint A = a0, B = b0, C = c0, D = d0;

            for (int i = 0; i < 64; i++)
            {
                uint F;
                int g;

                if (i < 16)
                {
                    F = (B & C) | (~B & D);
                    g = i;
                }
                else if (i < 32)
                {
                    F = (D & B) | (~D & C);
                    g = (5 * i + 1) % 16;
                }
                else if (i < 48)
                {
                    F = B ^ C ^ D;
                    g = (3 * i + 5) % 16;
                }
                else
                {
                    F = C ^ (B | ~D);
                    g = (7 * i) % 16;
                }

                F = F + A + K[i] + M[g];
                A = D;
                D = C;
                C = B;
                B = B + ((F << s[i]) | (F >> (32 - s[i])));
            }

            a0 += A;
            b0 += B;
            c0 += C;
            d0 += D;
        }

        return _u_MD5_UInt32ToHexLE(a0)
             + _u_MD5_UInt32ToHexLE(b0)
             + _u_MD5_UInt32ToHexLE(c0)
             + _u_MD5_UInt32ToHexLE(d0);
    }

    // <summary>
    // Encodes a string to a UTF-8 byte array. Handles ASCII (1 byte), 2-byte, and 3-byte sequences.
    // Surrogate pairs (characters above U+FFFF) are not needed for player display names.
    // </summary>
    private byte[] _u_MD5_UTF8GetBytes(string s)
    {
        int byteCount = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int c = (int)s[i];
            if (c < 0x80) byteCount += 1;
            else if (c < 0x800) byteCount += 2;
            else byteCount += 3;
        }

        byte[] bytes = new byte[byteCount];
        int pos = 0;
        for (int i = 0; i < s.Length; i++)
        {
            int c = (int)s[i];
            if (c < 0x80)
            {
                bytes[pos++] = (byte)c;
            }
            else if (c < 0x800)
            {
                bytes[pos++] = (byte)(0xC0 | (c >> 6));
                bytes[pos++] = (byte)(0x80 | (c & 0x3F));
            }
            else
            {
                bytes[pos++] = (byte)(0xE0 | (c >> 12));
                bytes[pos++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                bytes[pos++] = (byte)(0x80 | (c & 0x3F));
            }
        }
        return bytes;
    }

    // <summary>
    // Converts a uint to an 8-character lowercase hex string in little-endian byte order,
    // as required by the MD5 digest output format.
    // </summary>
    private string _u_MD5_UInt32ToHexLE(uint value)
    {
        const string h = "0123456789abcdef";
        string result = "";
        for (int i = 0; i < 4; i++)
        {
            byte b = (byte)((value >> (i * 8)) & 0xFF);
            result += "" + h[b >> 4] + h[b & 0x0F];
        }
        return result;
    }
}
