// UdonMQTT Security Manager: who acts as the MQTT data ingress, and who may decide that.
// Developed by Cyrie. MIT licensed, see LICENSE in the package root.
//
// One per world. The UdonMQTT Manager(s) ask it whether the local player is the active ingress
// user: the one client whose bridge feeds the broker's messages into the world and carries the
// world's publishes out. Consumers that relay MQTT data to the other players ask it whether the
// sender of a relay event is that player.
//
// Who may change the settings in-world:
//   - the instance owner, always;
//   - the instance master, only while `allowWhitelistedMasters` is on AND the master's display
//     name is on the master whitelist (the inspector list, plus the names the instance owner
//     adds in-world).
//   Nobody else. VRChat sets isInstanceOwner only in Invite / Invite+ / Friends / Friends+
//   instances; in Public and Group instances nobody is the instance owner, so there a
//   whitelisted master manages, or nobody does and the automatic selection runs untouched.
//
// Who becomes the ingress: whoever a manager picks in-world, any present player. The inspector
// lists only seed the automatic choice (the whitelisted player present longest) while nobody
// has picked. `ingressFromWhitelistOnly` (off by default) locks the in-world pick to the lists
// too, for worlds that want the bridge hard-wired in the editor.
//
// Trust model (details and sources in Documentation~/SECURITY.md):
//   - Every client validates every change itself. The remotely callable surface is the four
//     Net* methods; each one authorizes NetworkCalling.CallingPlayer, which the VRChat servers
//     authenticate, and silently drops everything else. Every local-only member is `_u_`
//     prefixed, which keeps it out of reach of SendCustomNetworkEvent.
//   - isMaster alone never grants anything: the master changes whenever the current one leaves,
//     crashes or sleeps, so whoever outlasts the room becomes master.
//   - The synced copy of the state is a late-joiner snapshot, nothing more. It is applied only
//     while the object is owned by someone who may manage; otherwise it is ignored and the
//     authority present (if any) replaces it with a NetState broadcast. OnOwnershipRequest
//     refuses every other owner, OnOwnershipTransferred lets the authority take the object back.
//   - Changes carry a sequence number and the changer's playerId as tie-break; older or
//     replayed changes are dropped.
//   - Display names are compared trimmed, with VRChat's "." -> U+2024 sanitizer undone. Copy
//     names on the inspector lists from vrchat.com. The lists are allow lists (the Creator
//     Guidelines permit allow lists and forbid block lists).
//   - Nothing here is reachable over MQTT: a security change never comes from the broker, only
//     from a manager's client.

using System;
using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon.Common.Interfaces;

[
    UdonBehaviourSyncMode(BehaviourSyncMode.Manual),
    DefaultExecutionOrder(-9500), // before UdonMQTTManager (-9000): the managers register in their Start
]
public class UdonMQTTSecurityManager : UdonSharpBehaviour
{
    const int MAX_PLAYERS = 100;              // instance cap is 82 (80 + 2 reserved)
    const int MAX_LISTENERS = 16;
    const int MAX_RUNTIME_MASTERS = 8;
    const int MAX_NAME_UNITS = 32;            // display names are 4-15 chars plus a 4-char platform tag at most
    const int MAX_MASTERS_UNITS = MAX_RUNTIME_MASTERS * (MAX_NAME_UNITS + 1);
    const float TICK_SECONDS = 5f;            // safety net for isMaster flips without an event
    const float JOIN_STATE_DELAY = 2.5f;      // a joiner's behaviours are up by then (same as the project's blinds)
    const float RETAKE_DELAY = 1f;
    const string LOG_PREFIX = "[UdonMQTTSecurity]";

    // _u_GetIngressSource()
    public const int SOURCE_OFF = 0;          // ingress switched off by a manager
    public const int SOURCE_NONE = 1;         // nobody qualifies (no whitelisted player present, or auto-select off)
    public const int SOURCE_AUTO = 2;         // the whitelisted player present longest
    public const int SOURCE_SET = 3;          // chosen by a manager
    // _u_RoleOf()
    public const int ROLE_PLAYER = 0;
    public const int ROLE_MASTER = 1;         // master, but not trusted (toggle off or not whitelisted)
    public const int ROLE_TRUSTED_MASTER = 2; // master, toggle on, whitelisted: may manage
    public const int ROLE_OWNER = 3;          // instance owner: may manage and whitelist masters

    [Header("Ingress (the bridge client)")]
    [SerializeField, Tooltip("Display names of the players whose client may act as the MQTT ingress (bridge). Leave empty to use the whitelistedUsers of the registered UdonMQTT Managers.")]
    private string[] ingressWhitelist = new string[0];
    [SerializeField, Tooltip("While no manager has chosen an ingress user, the whitelisted player who has been in the instance longest is it (one client at a time). Off = nobody is the ingress until a manager chooses.")]
    private bool autoSelectIngress = true;
    [SerializeField, Tooltip("OFF (default): a manager may pick any present player as the ingress in-world; the lists only seed the automatic choice. ON: the pick is locked to the whitelisted players too (the bridge is hard-wired in the editor).")]
    private bool ingressFromWhitelistOnly = false;

    [Header("Who may manage")]
    [SerializeField, Tooltip("The instance owner may always manage. ON: the instance master may manage too, but only when their display name is on the master whitelist (below, or added in-world by the instance owner). OFF (default): owner only. isMaster alone is never trusted.")]
    private bool allowWhitelistedMasters = false;
    [SerializeField, Tooltip("Masters trusted to manage while 'Allow Whitelisted Masters' is on. The instance owner can add more in-world (not saved between instances).")]
    private string[] masterWhitelist = new string[0];

    [SerializeField, Tooltip("Log every accepted and rejected change.")]
    private bool debugMode = false;

    // Late-joiner snapshot (Manual sync). Applied only while the object's owner may manage.
    [UdonSynced] private string syncIngress = "";
    [UdonSynced] private bool syncEnabled = true;
    [UdonSynced] private string syncMasters = "";
    [UdonSynced] private int syncSeq = 0;
    [UdonSynced] private int syncSeqBy = 0;

    // Validated state
    private string _override = "";            // the ingress a manager chose ("" = automatic)
    private bool _enabled = true;             // the kill switch
    private string[] _runtimeMasters;         // masters the instance owner whitelisted in-world
    private int _runtimeCount = 0;
    private int _seq = 0;
    private int _seqBy = 0;
    private bool _haveState = false;          // a validated state (snapshot or NetState) has arrived

    // Resolved from the state and the players present
    private string _ingressName = "";
    private int _ingressPlayerId = -1;
    private int _ingressSource = SOURCE_NONE;

    private UdonSharpBehaviour[] _listeners;  // get _u_SecurityChanged
    private int _listenerCount = 0;
    private UdonMQTTManager[] _managers;      // their whitelists are the candidates when ingressWhitelist is empty
    private int _managerCount = 0;
    private VRCPlayerApi[] _players;
    private bool _initialized = false;
    private bool _tickArmed = false;
    private bool _retakePending = false;
    private bool _stateSendPending = false;

    // ------------------------------------------------------------------
    // Lifecycle
    // ------------------------------------------------------------------

    private void _u_EnsureInit()
    {
        if (_initialized) return;
        _initialized = true;
        _listeners = new UdonSharpBehaviour[MAX_LISTENERS];
        _managers = new UdonMQTTManager[MAX_LISTENERS];
        _runtimeMasters = new string[MAX_RUNTIME_MASTERS];
        for (int i = 0; i < MAX_RUNTIME_MASTERS; i++) _runtimeMasters[i] = "";
        _players = new VRCPlayerApi[MAX_PLAYERS];
    }

    void Start()
    {
        _u_EnsureInit();
        _u_Reevaluate(false);
        _u_ArmTick();
    }

    // Managers and panels register here; they get _u_SecurityChanged whenever the ingress may have moved.
    public void _u_RegisterListener(UdonSharpBehaviour listener)
    {
        _u_EnsureInit();
        if (listener == null) return;
        for (int i = 0; i < _listenerCount; i++) if (_listeners[i] == listener) return;
        if (_listenerCount < MAX_LISTENERS)
        {
            _listeners[_listenerCount] = listener;
            _listenerCount++;
        }
        else Debug.LogWarning(LOG_PREFIX + " Listener table full (" + MAX_LISTENERS + ").");
    }

    // A UdonMQTT Manager registers itself (its Start). Its whitelistedUsers join the ingress candidates when
    // this object's ingressWhitelist is empty.
    public void _u_RegisterManager(UdonMQTTManager manager)
    {
        _u_EnsureInit();
        if (manager == null) return;
        _u_RegisterListener(manager);
        for (int i = 0; i < _managerCount; i++) if (_managers[i] == manager) return;
        if (_managerCount < MAX_LISTENERS)
        {
            _managers[_managerCount] = manager;
            _managerCount++;
        }
        _u_Reevaluate(true);
    }

    private void _u_NotifyListeners()
    {
        for (int i = 0; i < _listenerCount; i++)
        {
            if (_listeners[i] != null) _listeners[i].SendCustomEvent("_u_SecurityChanged");
        }
    }

    private void _u_ArmTick()
    {
        if (_tickArmed) return;
        _tickArmed = true;
        SendCustomEventDelayedSeconds(nameof(_u_Tick), TICK_SECONDS);
    }

    public void _u_Tick()
    {
        _tickArmed = false;
        _u_Reevaluate(false);
        _u_ArmTick();
    }

    public void _u_Refresh()
    {
        _u_Reevaluate(true);
    }

    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        _u_EnsureInit();
        _u_Reevaluate(false);
        if (player == null) return;
        if (player.isLocal)
        {
            _u_ScheduleRetake();
            return;
        }
        // The authority hands the joiner the validated state; the synced snapshot alone is trusted only while a
        // manager owns the object.
        if (_u_IsLocalAuthority()) _u_ScheduleStateSend(JOIN_STATE_DELAY);
    }

    public override void OnPlayerLeft(VRCPlayerApi player)
    {
        // the player list updates after the event
        SendCustomEventDelayedFrames(nameof(_u_Refresh), 1);
        _u_ScheduleRetake();
    }

    public override void OnMasterTransferred(VRCPlayerApi newMaster)
    {
        _u_Reevaluate(true);
        _u_ScheduleRetake();
    }

    // ------------------------------------------------------------------
    // Policy
    // ------------------------------------------------------------------

    // VRChat's text sanitizer swaps "." for U+2024 (ONE DOT LEADER), and a stray space in the inspector must not
    // lock anyone out: trim, undo the swap, then compare ordinal.
    private string _u_Norm(string name)
    {
        if (name == null) return "";
        return name.Trim().Replace("․", ".");
    }

    private bool _u_SameName(string a, string b)
    {
        return _u_Norm(a) == _u_Norm(b);
    }

    private bool _u_InList(string[] list, int count, string name)
    {
        if (list == null) return false;
        string n = _u_Norm(name);
        if (n.Length == 0) return false;
        for (int i = 0; i < count && i < list.Length; i++)
        {
            if (_u_Norm(list[i]) == n) return true;
        }
        return false;
    }

    // A name as it travels: trimmed, no line breaks (the snapshot joins names with '\n'), bounded.
    private string _u_Clip(string name)
    {
        if (name == null) return "";
        string n = name.Replace("\n", "").Replace("\r", "").Trim();
        if (n.Length > MAX_NAME_UNITS) n = n.Substring(0, MAX_NAME_UNITS);
        return n;
    }

    public bool _u_IsMasterWhitelisted(string displayName)
    {
        if (_u_InList(masterWhitelist, masterWhitelist != null ? masterWhitelist.Length : 0, displayName)) return true;
        return _u_InList(_runtimeMasters, _runtimeCount, displayName);
    }

    // May this player change the settings? The instance owner always; a master only when the toggle is on and
    // their name is whitelisted.
    public bool _u_CanManage(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player)) return false;
        if (player.isInstanceOwner) return true;
        if (allowWhitelistedMasters && player.isMaster && _u_IsMasterWhitelisted(player.displayName)) return true;
        return false;
    }

    // May this player add or remove whitelisted masters? The instance owner only (a trusted master must not be
    // able to make more masters trusted).
    public bool _u_CanWhitelist(VRCPlayerApi player)
    {
        return Utilities.IsValid(player) && player.isInstanceOwner;
    }

    public int _u_RoleOf(VRCPlayerApi player)
    {
        if (!Utilities.IsValid(player)) return ROLE_PLAYER;
        if (player.isInstanceOwner) return ROLE_OWNER;
        if (player.isMaster) return (allowWhitelistedMasters && _u_IsMasterWhitelisted(player.displayName)) ? ROLE_TRUSTED_MASTER : ROLE_MASTER;
        return ROLE_PLAYER;
    }

    public int _u_LocalRole()
    {
        return _u_RoleOf(Networking.LocalPlayer);
    }

    public bool _u_CanLocalManage()
    {
        return _u_CanManage(Networking.LocalPlayer);
    }

    public bool _u_CanLocalWhitelist()
    {
        return _u_CanWhitelist(Networking.LocalPlayer);
    }

    public bool _u_MastersAllowed()
    {
        return allowWhitelistedMasters;
    }

    public bool _u_AutoSelect()
    {
        return autoSelectIngress;
    }

    public bool _u_WhitelistOnly()
    {
        return ingressFromWhitelistOnly;
    }

    // May this name become the ingress? The ingress whitelist, or the registered managers' whitelists when it is
    // empty.
    public bool _u_IsIngressCandidate(string displayName)
    {
        if (ingressWhitelist != null && ingressWhitelist.Length > 0) return _u_InList(ingressWhitelist, ingressWhitelist.Length, displayName);
        for (int i = 0; i < _managerCount; i++)
        {
            if (_managers[i] != null && _managers[i]._u_IsWhitelisted(displayName)) return true;
        }
        return false;
    }

    private bool _u_InstanceOwnerPresent()
    {
        int count = _u_FillPlayers();
        for (int i = 0; i < count; i++)
        {
            VRCPlayerApi p = _players[i];
            if (Utilities.IsValid(p) && p.isInstanceOwner) return true;
        }
        return false;
    }

    // The one client that writes the snapshot and answers joiners: the instance owner when present, otherwise a
    // trusted master. Never two at once.
    private bool _u_IsLocalAuthority()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!Utilities.IsValid(local)) return false;
        if (local.isInstanceOwner) return true;
        if (!allowWhitelistedMasters || !local.isMaster) return false;
        if (!_u_IsMasterWhitelisted(local.displayName)) return false;
        return !_u_InstanceOwnerPresent();
    }

    // ------------------------------------------------------------------
    // Resolution: who is the ingress right now
    // ------------------------------------------------------------------

    private int _u_FillPlayers()
    {
        _u_EnsureInit();
        int count = VRCPlayerApi.GetPlayerCount();
        if (count <= 0) return 0;
        if (count > MAX_PLAYERS) count = MAX_PLAYERS;
        VRCPlayerApi.GetPlayers(_players);
        return count;
    }

    private void _u_Reevaluate(bool force)
    {
        _u_EnsureInit();
        string name = "";
        int id = -1;
        int source = SOURCE_NONE;
        int count = _u_FillPlayers();
        if (!_enabled)
        {
            source = SOURCE_OFF;
        }
        else
        {
            if (_override.Length > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    VRCPlayerApi p = _players[i];
                    if (!Utilities.IsValid(p)) continue;
                    if (!_u_SameName(p.displayName, _override)) continue;
                    if (ingressFromWhitelistOnly && !_u_IsIngressCandidate(p.displayName)) continue;
                    name = p.displayName;
                    id = p.playerId;
                    source = SOURCE_SET;
                    break;
                }
            }
            if (id < 0 && autoSelectIngress)
            {
                // the whitelisted player present longest = the lowest playerId (ids are never reused in an instance)
                for (int i = 0; i < count; i++)
                {
                    VRCPlayerApi p = _players[i];
                    if (!Utilities.IsValid(p)) continue;
                    if (!_u_IsIngressCandidate(p.displayName)) continue;
                    if (id >= 0 && p.playerId >= id) continue;
                    name = p.displayName;
                    id = p.playerId;
                    source = SOURCE_AUTO;
                }
            }
        }
        bool changed = id != _ingressPlayerId || source != _ingressSource || name != _ingressName;
        _ingressName = name;
        _ingressPlayerId = id;
        _ingressSource = source;
        if (changed && debugMode) Debug.Log(LOG_PREFIX + " Ingress: " + (id < 0 ? "nobody" : name + " (#" + id + ")") + " source " + _u_SourceName(source));
        if (changed || force) _u_NotifyListeners();
    }

    public string _u_SourceName(int source)
    {
        if (source == SOURCE_OFF) return "OFF";
        if (source == SOURCE_AUTO) return "AUTO";
        if (source == SOURCE_SET) return "SET";
        return "NONE";
    }

    public string _u_GetIngressName() { return _ingressName; }
    public int _u_GetIngressPlayerId() { return _ingressPlayerId; }
    public int _u_GetIngressSource() { return _ingressSource; }
    public string _u_GetOverride() { return _override; }
    public bool _u_GetEnabled() { return _enabled; }
    public bool _u_HasState() { return _haveState; }
    public int _u_GetSeq() { return _seq; }

    // Is the local client the active ingress (the bridge)?
    public bool _u_IsLocalIngress()
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        return _ingressPlayerId >= 0 && Utilities.IsValid(local) && local.playerId == _ingressPlayerId;
    }

    // Is this player the active ingress? Receivers of relayed MQTT data call it with NetworkCalling.CallingPlayer.
    public bool _u_IsIngressPlayer(VRCPlayerApi player)
    {
        return _ingressPlayerId >= 0 && Utilities.IsValid(player) && player.playerId == _ingressPlayerId;
    }

    public string _u_InstanceOwnerName()
    {
        int count = _u_FillPlayers();
        for (int i = 0; i < count; i++)
        {
            VRCPlayerApi p = _players[i];
            if (Utilities.IsValid(p) && p.isInstanceOwner) return p.displayName;
        }
        return "";
    }

    public string _u_MasterName()
    {
        int count = _u_FillPlayers();
        for (int i = 0; i < count; i++)
        {
            VRCPlayerApi p = _players[i];
            if (Utilities.IsValid(p) && p.isMaster) return p.displayName;
        }
        return "";
    }

    public int _u_StaticMasterCount() { return masterWhitelist != null ? masterWhitelist.Length : 0; }
    public string _u_StaticMasterAt(int i) { return (masterWhitelist != null && i >= 0 && i < masterWhitelist.Length && masterWhitelist[i] != null) ? masterWhitelist[i] : ""; }
    public int _u_RuntimeMasterCount() { return _runtimeCount; }
    public string _u_RuntimeMasterAt(int i) { return (_runtimeMasters != null && i >= 0 && i < _runtimeCount) ? _runtimeMasters[i] : ""; }

    // ------------------------------------------------------------------
    // Requests (local API for panels). The local client applies the change after its own check and sends it
    // to the others, who check the calling player themselves. Returns false when this client may not.
    // ------------------------------------------------------------------

    public bool _u_RequestSetIngress(string displayName)
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!_u_CanManage(local)) return false;
        string name = _u_Clip(displayName);
        if (name.Length > 0 && ingressFromWhitelistOnly && !_u_IsIngressCandidate(name)) return false;
        int seq = _seq + 1;
        _u_Accept(seq, local.playerId);
        _override = name;
        _u_AfterChange("ingress " + (name.Length == 0 ? "AUTO" : name) + " set by " + local.displayName);
        if (Networking.IsClogged) _u_ScheduleStateSend(2f);
        else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.Others, nameof(NetSetIngress), name, seq);
        return true;
    }

    public bool _u_RequestAutoIngress()
    {
        return _u_RequestSetIngress("");
    }

    public bool _u_RequestSetEnabled(bool on)
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!_u_CanManage(local)) return false;
        int seq = _seq + 1;
        _u_Accept(seq, local.playerId);
        _enabled = on;
        _u_AfterChange("ingress " + (on ? "enabled" : "DISABLED") + " by " + local.displayName);
        if (Networking.IsClogged) _u_ScheduleStateSend(2f);
        else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.Others, nameof(NetSetEnabled), on, seq);
        return true;
    }

    // The instance owner adds (add = true) or removes a master's name on the runtime whitelist.
    public bool _u_RequestWhitelistMaster(string displayName, bool add)
    {
        VRCPlayerApi local = Networking.LocalPlayer;
        if (!_u_CanWhitelist(local)) return false;
        string name = _u_Clip(displayName);
        if (name.Length == 0) return false;
        if (add && _runtimeCount >= MAX_RUNTIME_MASTERS && !_u_InList(_runtimeMasters, _runtimeCount, name)) return false;
        int seq = _seq + 1;
        _u_Accept(seq, local.playerId);
        if (add) _u_AddRuntimeMaster(name);
        else _u_RemoveRuntimeMaster(name);
        _u_AfterChange("master whitelist " + (add ? "+ " : "- ") + name + " by " + local.displayName);
        if (Networking.IsClogged) _u_ScheduleStateSend(2f);
        else NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.Others, nameof(NetWhitelistMaster), name, add, seq);
        return true;
    }

    // ------------------------------------------------------------------
    // Network surface. The ONLY remotely callable members. Each one trusts nothing but the calling player.
    // ------------------------------------------------------------------

    [NetworkCallable(maxEventsPerSecond: 5)]
    public void NetSetIngress(string displayName, int seq)
    {
        _u_EnsureInit();
        VRCPlayerApi caller = NetworkCalling.CallingPlayer;
        if (!_u_CanManage(caller))
        {
            _u_Rejected("NetSetIngress", caller);
            return;
        }
        if (!_u_Newer(seq, caller.playerId)) return;
        string name = _u_Clip(displayName);
        _u_Accept(seq, caller.playerId);
        _override = name;
        _u_AfterChange("ingress " + (name.Length == 0 ? "AUTO" : name) + " set by " + caller.displayName);
    }

    [NetworkCallable(maxEventsPerSecond: 5)]
    public void NetSetEnabled(bool on, int seq)
    {
        _u_EnsureInit();
        VRCPlayerApi caller = NetworkCalling.CallingPlayer;
        if (!_u_CanManage(caller))
        {
            _u_Rejected("NetSetEnabled", caller);
            return;
        }
        if (!_u_Newer(seq, caller.playerId)) return;
        _u_Accept(seq, caller.playerId);
        _enabled = on;
        _u_AfterChange("ingress " + (on ? "enabled" : "DISABLED") + " by " + caller.displayName);
    }

    [NetworkCallable(maxEventsPerSecond: 5)]
    public void NetWhitelistMaster(string displayName, bool add, int seq)
    {
        _u_EnsureInit();
        VRCPlayerApi caller = NetworkCalling.CallingPlayer;
        if (!_u_CanWhitelist(caller))
        {
            _u_Rejected("NetWhitelistMaster", caller);
            return;
        }
        if (!_u_Newer(seq, caller.playerId)) return;
        string name = _u_Clip(displayName);
        if (name.Length == 0) return;
        _u_Accept(seq, caller.playerId);
        if (add) _u_AddRuntimeMaster(name);
        else _u_RemoveRuntimeMaster(name);
        _u_AfterChange("master whitelist " + (add ? "+ " : "- ") + name + " by " + caller.displayName);
    }

    // The authority's answer to a joiner (and its fallback while the network is clogged): the whole state.
    [NetworkCallable(maxEventsPerSecond: 5)]
    public void NetState(string ingress, bool on, string masters, int seq, int seqBy)
    {
        _u_EnsureInit();
        VRCPlayerApi caller = NetworkCalling.CallingPlayer;
        if (!_u_CanManage(caller))
        {
            _u_Rejected("NetState", caller);
            return;
        }
        if (_haveState && !_u_NewerOrSame(seq, seqBy)) return;
        _u_ApplyState(ingress, on, masters, seq, seqBy, "state from " + caller.displayName);
    }

    private void _u_Rejected(string what, VRCPlayerApi caller)
    {
        if (!debugMode) return;
        Debug.LogWarning(LOG_PREFIX + " Rejected " + what + " from " + (Utilities.IsValid(caller) ? caller.displayName + " (#" + caller.playerId + ")" : "an invalid player"));
    }

    // ------------------------------------------------------------------
    // State
    // ------------------------------------------------------------------

    private bool _u_Newer(int seq, int by)
    {
        return seq > _seq || (seq == _seq && by > _seqBy);
    }

    private bool _u_NewerOrSame(int seq, int by)
    {
        return seq > _seq || (seq == _seq && by >= _seqBy);
    }

    private void _u_Accept(int seq, int by)
    {
        _seq = seq;
        _seqBy = by;
    }

    private void _u_AddRuntimeMaster(string name)
    {
        if (_u_InList(_runtimeMasters, _runtimeCount, name)) return;
        if (_runtimeCount >= MAX_RUNTIME_MASTERS) return;
        _runtimeMasters[_runtimeCount] = name;
        _runtimeCount++;
    }

    private void _u_RemoveRuntimeMaster(string name)
    {
        string n = _u_Norm(name);
        int w = 0;
        for (int i = 0; i < _runtimeCount; i++)
        {
            if (_u_Norm(_runtimeMasters[i]) == n) continue;
            _runtimeMasters[w] = _runtimeMasters[i];
            w++;
        }
        for (int i = w; i < _runtimeCount; i++) _runtimeMasters[i] = "";
        _runtimeCount = w;
    }

    private string _u_JoinMasters()
    {
        string s = "";
        for (int i = 0; i < _runtimeCount; i++)
        {
            if (i > 0) s += "\n";
            s += _runtimeMasters[i];
        }
        return s;
    }

    // Walks by position, never throws: a bounded number of bounded names, anything beyond is dropped.
    private void _u_SplitMasters(string s)
    {
        for (int i = 0; i < MAX_RUNTIME_MASTERS; i++) _runtimeMasters[i] = "";
        _runtimeCount = 0;
        if (s == null || s.Length == 0) return;
        if (s.Length > MAX_MASTERS_UNITS) s = s.Substring(0, MAX_MASTERS_UNITS);
        int start = 0;
        int len = s.Length;
        while (start < len && _runtimeCount < MAX_RUNTIME_MASTERS)
        {
            int nl = s.IndexOf('\n', start);
            if (nl < 0) nl = len;
            if (nl > start) _u_AddRuntimeMaster(_u_Clip(s.Substring(start, nl - start)));
            start = nl + 1;
        }
    }

    private void _u_ApplyState(string ingress, bool on, string masters, int seq, int seqBy, string what)
    {
        _u_Accept(seq, seqBy);
        _override = _u_Clip(ingress);
        _enabled = on;
        _u_SplitMasters(masters);
        _u_AfterChange(what);
    }

    private void _u_AfterChange(string what)
    {
        _haveState = true;
        if (debugMode) Debug.Log(LOG_PREFIX + " " + what + " (seq " + _seq + ")");
        _u_Reevaluate(true);
        if (_u_IsLocalAuthority())
        {
            // the snapshot follows: write it if we hold the object, else take it (the transfer event serializes)
            if (Networking.IsOwner(gameObject)) _u_Serialize();
            else Networking.SetOwner(Networking.LocalPlayer, gameObject);
        }
    }

    private void _u_Serialize()
    {
        if (!Networking.IsOwner(gameObject)) return;
        syncIngress = _override;
        syncEnabled = _enabled;
        syncMasters = _u_JoinMasters();
        syncSeq = _seq;
        syncSeqBy = _seqBy;
        RequestSerialization();
    }

    private void _u_ScheduleStateSend(float delay)
    {
        if (_stateSendPending) return;
        _stateSendPending = true;
        SendCustomEventDelayedSeconds(nameof(_u_SendState), delay);
    }

    public void _u_SendState()
    {
        _stateSendPending = false;
        if (!_u_IsLocalAuthority()) return;
        if (Networking.IsClogged)
        {
            _u_ScheduleStateSend(2f);
            return;
        }
        NetworkCalling.SendCustomNetworkEvent((IUdonEventReceiver)this, NetworkEventTarget.Others, nameof(NetState), _override, _enabled, _u_JoinMasters(), _seq, _seqBy);
    }

    // ------------------------------------------------------------------
    // Ownership and the snapshot
    // ------------------------------------------------------------------

    // Only someone who may manage may own the object. (Runs on the requester and the owner; a modified client can
    // skip its own copy, which is why the snapshot is also checked against the owner on arrival.)
    public override bool OnOwnershipRequest(VRCPlayerApi requestingPlayer, VRCPlayerApi requestedOwner)
    {
        return _u_CanManage(requestedOwner);
    }

    public override void OnOwnershipTransferred(VRCPlayerApi player)
    {
        _u_ScheduleRetake();
    }

    private void _u_ScheduleRetake()
    {
        if (_retakePending) return;
        _retakePending = true;
        SendCustomEventDelayedSeconds(nameof(_u_Retake), RETAKE_DELAY);
    }

    // The authority holds the object: when we hold it, refresh the snapshot; when a manager holds it, leave it
    // (their snapshot is valid); when anyone else holds it (an owner left, master inherited), take it.
    public void _u_Retake()
    {
        _retakePending = false;
        if (!_u_IsLocalAuthority()) return;
        if (Networking.IsOwner(gameObject))
        {
            _u_Serialize();
            return;
        }
        VRCPlayerApi owner = Networking.GetOwner(gameObject);
        if (_u_CanManage(owner)) return;
        Networking.SetOwner(Networking.LocalPlayer, gameObject);
    }

    public override void OnDeserialization()
    {
        _u_EnsureInit();
        VRCPlayerApi owner = Networking.GetOwner(gameObject);
        if (!_u_CanManage(owner))
        {
            if (debugMode) Debug.Log(LOG_PREFIX + " Ignoring a snapshot from " + (Utilities.IsValid(owner) ? owner.displayName : "nobody") + ": not a manager.");
            _u_ScheduleRetake();
            return;
        }
        if (_haveState && !_u_NewerOrSame(syncSeq, syncSeqBy)) return;
        _u_ApplyState(syncIngress, syncEnabled, syncMasters, syncSeq, syncSeqBy, "snapshot from " + owner.displayName);
    }

    // ------------------------------------------------------------------
    // Editor
    // ------------------------------------------------------------------
#if UNITY_EDITOR
    [NonSerialized] public string editorIngressName = "";
    [NonSerialized] public int editorIngressPlayerId = -1;
    [NonSerialized] public string editorIngressSource = "";
    [NonSerialized] public string editorOverride = "";
    [NonSerialized] public bool editorEnabled = true;
    [NonSerialized] public int editorLocalRole = 0;
    [NonSerialized] public bool editorCanManage = false;
    [NonSerialized] public bool editorIsAuthority = false;
    [NonSerialized] public string editorRuntimeMasters = "";
    [NonSerialized] public string editorObjectOwner = "";
    [NonSerialized] public string editorInstanceOwner = "";
    [NonSerialized] public string editorMaster = "";
    [NonSerialized] public int editorSeq = 0;
    [NonSerialized] public bool editorHaveState = false;
    [NonSerialized] public int editorListeners = 0;

    // Copies the runtime state into public fields for the custom inspector (same pattern as the manager).
    public void _u_EditorRefreshState()
    {
        _u_EnsureInit();
        editorIngressName = _ingressName;
        editorIngressPlayerId = _ingressPlayerId;
        editorIngressSource = _u_SourceName(_ingressSource);
        editorOverride = _override;
        editorEnabled = _enabled;
        editorLocalRole = _u_LocalRole();
        editorCanManage = _u_CanLocalManage();
        editorIsAuthority = _u_IsLocalAuthority();
        editorRuntimeMasters = _u_JoinMasters().Replace("\n", ", ");
        VRCPlayerApi owner = Networking.GetOwner(gameObject);
        editorObjectOwner = Utilities.IsValid(owner) ? owner.displayName : "";
        editorInstanceOwner = _u_InstanceOwnerName();
        editorMaster = _u_MasterName();
        editorSeq = _seq;
        editorHaveState = _haveState;
        editorListeners = _listenerCount;
    }

    // Smoke test: name normalization, the bounded master-list parser, and (when this client may manage) a
    // set / auto round trip. Idempotent.
    public void _EDITOR_TEST()
    {
        _u_EnsureInit();
        bool ok = true;
        if (!_u_SameName("Cyrus․Otter ", "Cyrus.Otter")) { ok = false; Debug.LogError(LOG_PREFIX + " _EDITOR_TEST: U+2024 / trim normalization failed"); }
        string savedMasters = _u_JoinMasters();
        _u_SplitMasters("Alpha\n\n  Beta  \nGamma\nDelta\nEpsilon\nZeta\nEta\nTheta\nIota\nKappa");
        if (_runtimeCount != MAX_RUNTIME_MASTERS || _runtimeMasters[1] != "Beta") { ok = false; Debug.LogError(LOG_PREFIX + " _EDITOR_TEST: master list parse failed (" + _runtimeCount + ")"); }
        string longName = "";
        for (int i = 0; i < 200; i++) longName += "x";
        _u_SplitMasters(longName + "\n" + longName);
        if (_runtimeCount != 1 || _runtimeMasters[0].Length != MAX_NAME_UNITS) { ok = false; Debug.LogError(LOG_PREFIX + " _EDITOR_TEST: overlong names not bounded"); }
        _u_SplitMasters(savedMasters);
        if (_u_CanLocalManage())
        {
            string before = _override;
            VRCPlayerApi local = Networking.LocalPlayer;
            string me = Utilities.IsValid(local) ? local.displayName : "";
            bool wl = _u_IsIngressCandidate(me);
            bool set = _u_RequestSetIngress(me);
            if (set != (wl || !ingressFromWhitelistOnly)) { ok = false; Debug.LogError(LOG_PREFIX + " _EDITOR_TEST: set ingress answered " + set + " for a " + (wl ? "whitelisted" : "non-whitelisted") + " name"); }
            if (set && _u_GetIngressSource() != SOURCE_SET) { ok = false; Debug.LogError(LOG_PREFIX + " _EDITOR_TEST: source after set is " + _u_SourceName(_u_GetIngressSource())); }
            _u_RequestSetIngress(before);
        }
        else Debug.Log(LOG_PREFIX + " _EDITOR_TEST: this client may not manage (role " + _u_LocalRole() + "), request paths skipped");
        Debug.Log(LOG_PREFIX + " _EDITOR_TEST " + (ok ? "passed" : "FAILED"));
    }
#endif
}
