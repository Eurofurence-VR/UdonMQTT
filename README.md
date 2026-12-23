# UdonMQTT

MQTT for VRChat worlds, written in UdonSharp. A helper app on the same PC as VRChat, [UdonMQTT-Bridge](https://github.com/Eurofurence-VR/UdonMQTT-Bridge), connects the world to a real MQTT broker: the world's commands leave through the VRChat log file, and messages come back in over a virtual MIDI port. An in-Editor driver connects Play Mode to the broker directly, so worlds can be tested without leaving Unity.

![The demo scene: a board with the state of the link, a button and four lamps](Documentation~/images/mqtt-scene-playing.png)

**Contents:** [Installation](#installation) · [How it works](#how-it-works) · [Components](#components) · [Configuration](#configuration) · [Using it in your scripts](#using-udonmqtt-in-your-scripts) · [In-Editor testing](#in-editor-testing) · [Protocol reference](#protocol-reference) · [Changes](#changes)

**Requirements**

- Unity 2022.3 or Unity 6 (tested with 6000.0.67f1)
- `com.vrchat.worlds` 3.8.1 or newer (tested with 3.11.0-beta.1)
- [UdonMQTT-Bridge](https://github.com/Eurofurence-VR/UdonMQTT-Bridge) on the PC of the bridge account, with an MQTT broker

---

## Installation

From an empty world project to a lamp that is switched over MQTT. Steps 1 to 3 need only Unity and an MQTT broker, for example [Mosquitto](https://mosquitto.org/download/) on your own PC; steps 4 and 5 connect the world in VRChat.

The [setup guide](Documentation~/Setup%20Guide.md) goes the same way in more detail, with the security manager, the finished demo scene and [help when it does not work](Documentation~/Setup%20Guide.md#when-it-does-not-work).

### 1. Add the package to your project

1. Open **https://eurofurence-vr.github.io/vpm/** and click **Add to VRChat Creator Companion** (1). VCC opens and shows the repository: confirm with **I Understand, Add Repository**. In ALCOM, add the address below the button by hand.

   <img src="Documentation~/images/listing-add.png" width="480" alt="The download page: Add to VRChat Creator Companion">

2. In VCC, open your world project with **Manage Project** and click **+** beside **UdonMQTT**.
3. In Unity, choose **Window > TextMeshPro > Import TMP Essential Resources** and click **Import**. Every project needs this once; without it texts stay invisible, and Unity 6 shows red errors.

### 2. Place the manager

In the Project window open **Packages > UdonMQTT > Prefabs** and drag **UdonMQTT Manager** into the scene.

![The prefabs in the Project window](Documentation~/images/mqtt-folder.png)

Select it and fill in:

<img src="Documentation~/images/mqtt-manager.png" width="480" alt="Inspector of the UdonMQTT Manager">

| | Field | What to enter |
|---|---|---|
| 1 | Manager World Id | A name for this world, without spaces or `/`. |
| 2 | Whitelisted Users | The VRChat display name of the account that runs UdonMQTT-Bridge, exactly as VRChat shows it. For everybody else the manager stays off. |
| 3 | Security Manager | May stay empty. See [Security manager](#security-manager-optional). |

### 3. Test it in the editor

In Play Mode the editor talks to the broker itself. You need neither VRChat nor UdonMQTT-Bridge for this.

1. Drag **MQTT Example Lamp Bank** from **Packages > UdonMQTT > Examples > Prefabs** into the scene and assign the **UdonMQTT Manager** (1).

   <img src="Documentation~/images/mqtt-lamps.png" width="480" alt="Inspector of the example lamp bank">

2. Open **VRChat SDK > ClientSim** and set **Local Player Name** (1) to the name you entered as whitelisted user. Any other test player is not the bridge, and nothing is sent.

   <img src="Documentation~/images/clientsim-settings.png" width="480" alt="ClientSim settings">

3. Open **OTT Labs > UdonMQTT > Editor MQTT Settings**, enter the broker (1) and, if it wants one, the login (2). Click **Save** and press **Play**. The window shows **Connected**, and within about ten seconds the lamp bank appears under **Active Subscriptions** (5).

   <img src="Documentation~/images/mqtt-settings-playing.png" width="480" alt="Editor MQTT settings in Play Mode">

4. Enter the topic and the payload (3) and click **Publish** (4). The lamps change:

   | Topic | Payload |
   |---|---|
   | `udonmqtt/examples/lamps` | `l0,1;c0,0,255,64;l1,1;c1,255,32,0;l2,0;l3,1;` |

   ![The example lamps after the message](Documentation~/images/mqtt-examples-playing.png)

### 4. Set up the PC of the bridge account

This is the Windows PC where the whitelisted account plays VRChat.

1. Install [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html). Enter `UdonMQTT` as the port name (1) and click **+** (2).

   <img src="Documentation~/images/loopmidi-port.png" width="480" alt="loopMIDI: the UdonMQTT port">

2. On the **Advanced** tab switch **Feedback-Detection** off. Otherwise loopMIDI mutes the port as soon as there is traffic.

   <img src="Documentation~/images/loopmidi-feedback-off.png" width="480" alt="loopMIDI: feedback detection off">

3. Download the installer of **UdonMQTT-Bridge** from the [page of step 1](https://eurofurence-vr.github.io/vpm/) and run it. It tells you if the .NET 8 Desktop Runtime is missing.
4. Open the **Settings** tab of UdonMQTT-Bridge, fill in the fields, click **Save** (4) and then **Start**.

   <img src="Documentation~/images/bridge-settings.png" width="620" alt="UdonMQTT-Bridge settings">

   | | Field | What to enter |
   |---|---|---|
   | 1 | Broker Address, Port, Username, Password | Your broker. **Test Connection** checks it. |
   | 2 | Base Topic | `udonmqtt`. The world can only use topics that start with it. |
   | 3 | MIDI Port | `UdonMQTT`, the port of loopMIDI. |

### 5. Join the world

1. Upload the world with the VRChat SDK.
2. Give VRChat the launch option `--midi=UdonMQTT`. In Steam: right-click **VRChat**, **Properties > General > Launch Options**.
3. Start VRChat and join the world with the bridge account. All four lamps on the **Status** tab of UdonMQTT-Bridge turn green:

   <img src="Documentation~/images/bridge-status.png" width="620" alt="UdonMQTT-Bridge status">

The message of step 3, sent from any MQTT client, now switches the lamps in VRChat:

```
mosquitto_pub -h 127.0.0.1 -t udonmqtt/examples/lamps -m "l0,1;c0,0,255,64;l1,1;c1,255,32,0;l2,0;l3,1;"
```

### What next

- [Use UdonMQTT in your own scripts](#using-udonmqtt-in-your-scripts), with the [examples](Examples/README.md) as a pattern
- Several possible bridge accounts, or changing the bridge in the world: [Security manager](#security-manager-optional)
- A telephone in the world: [VR Phone World Edition](https://github.com/Eurofurence-VR/VR-Phone-World-Edition)

---

## How it works

```
                 Debug.Log lines                      MQTT
VRChat world  ---- log file ---->  UdonMQTT-Bridge  <------>  Broker
  (Udon)      <-- MIDI frames ---    (same PC)
```

Udon cannot open network connections, so UdonMQTT uses two channels VRChat already offers:

- **Egress (world -> broker):** `UdonMQTTManager` writes commands (`PUB`, `SUB`, ...) to the log with `Debug.Log`. The Bridge tails VRChat's log file and carries them out on MQTT.
- **Ingress (broker -> world):** the Bridge sends subscription acks and MQTT messages as TB2 records in MIDI frames (Note On / Note Off / Control Change) to a virtual MIDI port. VRChat, started with `--midi=<port>`, hands them to `UdonMQTTMidiIngress`, which checks and reassembles them for the manager.
- **Session:** the manager logs a `PING` about every 10 s, and the Bridge answers with a connection key that every command must carry. No answer within 15 s means the connection is lost; when the Bridge comes back or restarts, every subscriber gets `_u_HelperReconnected` and subscribes again.

Nothing of UdonMQTT runs per frame: MIDI events arrive as callbacks, and a delayed event steps the keepalive twice a second. Only one client in an instance runs the Bridge: a whitelisted player's (see [Who runs the bridge](#who-runs-the-bridge)).

## Components

| Component | Description |
|---|---|
| `UdonMQTT Manager.prefab` | The manager, ready to drop into a scene. Its child `MIDI Ingress` holds the MIDI receiver. |
| `UdonMQTTManager` (Udon) | Writes commands to the log, parses the TB2 records of the ingress, runs the keepalive, and dispatches messages to the subscribing scripts. |
| `UdonMQTTMidiIngress` (Udon) | Receives the MIDI frames (with a VRC Midi Listener on the same object), acknowledges each frame in the log and hands complete lines to the manager. Only the active ingress client listens. |
| `UdonMQTT Security Manager.prefab` / `UdonMQTTSecurityManager` (Udon) | Optional. Picks the ONE client that runs the bridge and lets the instance owner (and, if enabled, whitelisted masters) change that in-world. See [Security manager](#security-manager-optional) and `Documentation~/SECURITY.md`. |
| `UdonMQTTEditorDriver` (Editor) | In-Editor MQTT client for Play Mode. See [In-Editor testing](#in-editor-testing). |
| `Examples/` | A button that publishes and a lamp bank that subscribes, as prefabs, and a script that shows the state of the link. See `Examples/README.md`. |
| `Samples~/UdonMQTT Demo` | A finished scene with all of the above. Import it under **Window > Package Manager > UdonMQTT > Samples**. |

---

## Configuration

### Manager

The inspector fields of **UdonMQTT Manager.prefab**:

| Field | Description |
|---|---|
| `whitelistedUsers` | VRChat display names of the accounts that may run the bridge. Names are compared trimmed, with "." and U+2024 treated as equal. The package ships no names. |
| `securityManager` | Optional: the `UdonMQTTSecurityManager` of the scene, see [Security manager](#security-manager-optional). |
| `managerTopicPrefix` | First part of the [presence topic](#presence-topic). Default `udonmqtt/manager`. It must lie under the Bridge's `BaseTopic`, or the Bridge drops the presence messages. |
| `managerWorldId` | Second part of the presence topic and the `managerWorldId` field of its payload: a name for this world or deployment (e.g. `ef2026`), so that presence consumers can tell worlds apart on one broker. Only the world uses it; the Bridge has no setting for it. No spaces or `/`. |
| `debugMode` | Verbose logging. |

### Bridge

The README of [UdonMQTT-Bridge](https://github.com/Eurofurence-VR/UdonMQTT-Bridge) describes all of its settings. One of them matters for the world: `BaseTopic` (default `udonmqtt`) is the topic space the world may use. Every topic the world subscribes or publishes to, and the presence topic, must start with it.

### MIDI ingress in the world

The manager prefab needs nothing for MIDI: its child `MIDI Ingress` holds `UdonMQTTMidiIngress` and a VRC Midi Listener (Note On, Note Off, CC) pointing at it. A manager built by hand needs the same pair on any object; `mqttManager` may stay empty when that object sits under the manager. The client that runs the bridge must start VRChat with `--midi=<port>`; see the Bridge README.

Throughput follows the frame rate: one frame of up to 147 bytes per rendered frame, about 2.7 KB/s at 20 fps and 13-17 KB/s unlocked.

| `UdonMQTTMidiIngress` field | Description |
|---|---|
| `mqttManager` | The manager that gets the lines. Empty = the manager this object sits under. |
| `debugMode` | Logs every frame problem and every line. |

Read-only counters for panels: `FramesOk`, `FramesBad`, `FramesDuplicate`, `LinesOk`, `LinesBad`, `BytesOk`, `LastLineBytes`, `LastSeq`.

### Who runs the bridge

Only a whitelisted client sends commands and receives messages. Without a security manager, the manager's GameObject is disabled on join for everyone else, and every whitelisted player present is a bridge at the same time. With a security manager, the object stays active for everyone and exactly one whitelisted client is the bridge; the role moves when that player leaves or a manager chooses another.

### Security manager (optional)

`OTT Labs -> UdonMQTT -> Add Security Manager To Scene` drops **UdonMQTT Security Manager.prefab** into the scene and sets `securityManager` on every `UdonMQTTManager` in it (or do both by hand). Inspector:

| Field | Description |
|---|---|
| `ingressWhitelist` | Players whose client may be the bridge. Empty = the `whitelistedUsers` of the registered managers. |
| `autoSelectIngress` | While no manager has chosen, the whitelisted player who has been in the instance longest is the bridge. Off = nobody until a manager chooses. |
| `ingressFromWhitelistOnly` | **Off (default): a manager picks any present player in-world; the lists only seed the automatic choice.** On: the pick is locked to the whitelisted players. |
| `phoneUser` | Optional. The display name of the client that is the VR Phone (the bot in the phone's station) when that is not the bridge. Empty = the phone is whoever bridges. A manager SETs another name in-world, AUTO returns to this one. |
| `persistOwnerSettings` | Off (default). On: the instance owner's in-world lists and picks (ingress list, master list, SET bridge, SET phone) are saved in their PlayerData whenever they change, and applied again when the same player owns the next instance from its start. Nobody else applies a save; the kill switch is not saved. Needs `com.vrchat.worlds` 3.7.4 or newer. |
| `allowWhitelistedMasters` | **Off (default): only the instance owner manages.** On: the instance master manages too, but only while their name is on the master whitelist. `isMaster` alone is never trusted. |
| `masterWhitelist` | The masters trusted while the toggle is on. The instance owner can add more in-world (not kept between instances). |

Who may manage in-world: the **instance owner** always (VRChat sets `isInstanceOwner` only in Invite / Invite+ / Friends / Friends+ instances; in Public and Group instances nobody is the owner), and a **whitelisted master** when the toggle is on. Managers can choose the bridge player, switch back to automatic, switch the bridge off (kill switch) and - the instance owner only - add or remove whitelisted masters. Every client validates every change itself against `NetworkCalling.CallingPlayer`; the synced state is a late-joiner snapshot, applied only while a manager owns the object. Nothing in it can be changed over MQTT. The threat model is in `Documentation~/SECURITY.md`.

The inspector lists are a pre-whitelist. The instance owner adds names on top in-world (`_u_RequestWhitelistIngress`, 8 at most, not kept between instances), also names of players who have not joined yet, so a bot that arrives later is picked by AUTO or allowed under the lock.

Panels use the security manager's `_u_` API:

| Area | Methods |
|---|---|
| Local role | `_u_CanLocalManage()`, `_u_LocalRole()` (0 player, 1 master, 2 trusted master, 3 instance owner), `_u_InstanceOwnerName()`, `_u_MasterName()` |
| Bridge | `_u_GetIngressName()`, `_u_GetIngressPlayerId()`, `_u_GetIngressSource()` (0 OFF, 1 NONE, 2 AUTO, 3 SET), `_u_GetEnabled()`, `_u_RequestSetIngress(name)`, `_u_RequestAutoIngress()`, `_u_RequestSetEnabled(bool)` |
| Bridge list | `_u_RequestWhitelistIngress(name, add)`, `_u_IsIngressCandidate(name)`, `_u_StaticIngressCount()` / `_u_StaticIngressAt(i)`, `_u_RuntimeIngressCount()` / `_u_RuntimeIngressAt(i)` |
| Masters | `_u_RequestWhitelistMaster(name, add)`, `_u_IsMasterWhitelisted(name)`, `_u_StaticMasterCount()` / `_u_StaticMasterAt(i)`, `_u_RuntimeMasterCount()` / `_u_RuntimeMasterAt(i)` |
| Phone | `_u_RequestSetPhone(name)`, `_u_RequestAutoPhone()`, `_u_GetPhoneName()`, `_u_GetPhonePlayerId()` (-1 while absent), `_u_GetPhoneSource()` (0 BRIDGE, 1 SET, 2 FIXED), `_u_GetPhoneUser()`, `_u_IsLocalPhone()`, `_u_IsPhonePlayer(player)` |
| Saved settings | `_u_Persists()` |
| Notification | `_u_RegisterListener(this)` delivers `_u_SecurityChanged` whenever the bridge or the phone may have moved |

The requests return `false` when the local player may not make them.

---

## Using UdonMQTT in your scripts

Give your `UdonSharpBehaviour` a reference to the `UdonMQTTManager` and declare the field the manager writes each message into:

```csharp
[NonSerialized, HideInInspector] public string mqttData = "";
```

### Calls

```csharp
bool ok = mqttManager._u_MQTTSubscribe(connectionID, topic, this);   // slot 0..254, wildcards + and # allowed
bool ok = mqttManager._u_MQTTResubscribe(connectionID, newTopic);     // move a held slot to another topic
bool ok = mqttManager._u_MQTTUnsubscribe(connectionID, topic);
bool ok = mqttManager._u_MQTTPublish(topic, data, retain);            // retain: the broker keeps the last message
```

- Every call returns `false` and does nothing while this client is not the bridge or the session is not up yet. Nothing is queued: try again later, as the lamp bank example's subscribe loop does.
- A subscription holds a **slot** (`connectionID`, 0..254). A slot belongs to the script that subscribed it; only that script can subscribe it again. Pick a fixed slot per script and keep slots unique within the world. Publishing needs no slot.
- `true` means the command was written to the log, not that the broker has it. A subscription is confirmed by `_u_MQTTSubscribedTopic`.
- Topics must start with the Bridge's `BaseTopic` and must not lie under `<BaseTopic>/bridge`. The Bridge answers a refused subscription with an unsubscribe (`_u_MQTTUnsubscribedTopic`) and drops a refused publish.
- Messages to the world can carry up to 4096 UTF-16 units (the Bridge's `MaxMessageSizeBytes`, at most 4096 bytes); larger ones are dropped by the Bridge.

### Events

| Event | When |
|---|---|
| `_u_MQTTSubscribedTopic` | The subscription is confirmed. |
| `_u_MQTTDataReceived` | A message arrived on the slot; read it from `mqttData`. |
| `_u_MQTTUnsubscribedTopic` | The slot is gone: unsubscribed, refused by the Bridge, or this client stopped being the bridge. Subscribe again once `IsAuthorized` is true again. |
| `_u_MQTTResubscribedTopic` | A resubscription is confirmed. |
| `_u_HelperReconnected` | The Bridge came back after a lost connection or was restarted. Its subscriptions are gone: subscribe again here. |

### Bridge client and relayed data

- `mqttManager.IsAuthorized` is true while this client is the bridge. With a security manager it can change at any time: poll it, or register with the security manager for `_u_SecurityChanged`. `mqttManager.HasSecurityManager` tells which mode the world runs in.
- Only the bridge client receives MQTT messages. To share them, apply the data locally and relay it to `Others` with a network event; in the `[NetworkCallable]` receiver drop the event unless `mqttManager._u_IsIngressPlayer(NetworkCalling.CallingPlayer)` is true. Any client can send any network event; this check is what makes relayed MQTT data trustworthy. The lamp bank example shows the pattern. Without a security manager every whitelisted player passes the check.
- Keep every local-only public method `_`-prefixed, so a legacy `SendCustomNetworkEvent` from another client cannot invoke it.

### Presence topic

While a client is the bridge, its manager publishes its state (not retained) to

```
<managerTopicPrefix>/<managerWorldId>/<md5 of the display name>      e.g. udonmqtt/manager/ef2026/3f2a...
```

with the payload `{"status":"online","managerWorldId":"ef2026","time":"HH:mm:ss"}` (`time` is the client's local time). `online` is sent when the session comes up and again after a Bridge restart, `offline` when the client stops being the bridge. The player is identified only by the hash. The Bridge forwards these messages like any other publish and reads nothing from them; they are for dashboards and other consumers on the broker. The Bridge's own state is on its retained `<BaseTopic>/bridge/state` topic.

---

## In-Editor testing

The **Editor MQTT Driver** (`OTT Labs -> UdonMQTT -> Editor MQTT Settings…`) connects to a real MQTT broker during Play Mode and stands in for the Bridge: it reads the manager's log lines, talks to the broker, and injects the answers straight into `UdonMQTTManager`.

Host, port, TLS and credentials are set in the settings window, saved to `EditorPrefs`, and used from the next Play Mode entry. The driver reconnects with exponential backoff (2-60 s) and subscribes all active topics again after a reconnect.

| Tool | What it does |
|---|---|
| **Connection Flap** | Drops and restores the connection repeatedly (drop count and connected time configurable) to test the reconnect handling of your scripts. |
| **Message Blackhole** | Discards all incoming MQTT messages before they reach Udon, without disconnecting, to test stale-state handling. |
| **Ping Timeout Simulation** | Leaves the manager's `PING` unanswered, as an unresponsive Bridge would. |
| **Manual Container Inject** | Injects TB2 records (such as `m<id>,<len>:<payload>;`) straight into `UdonMQTTManager`, bypassing MQTT. Quick-fill buttons for `msg`, `key`, `sub-ok`, `unsub-ok` and a 16-record batch, plus an inject to one subscription ID. |
| **Test Publish** | Publishes to any topic from the editor; "Publish (no connection)" sends directly into Udon without the broker. |
| **Active Subscriptions** | Live view of all topic filters and their slots. |

---

## Protocol reference

For authors of a helper app. [UdonMQTT-Bridge](https://github.com/Eurofurence-VR/UdonMQTT-Bridge) implements all of it.

### Commands (world -> helper, in the log)

Every command line starts with `[UdonMQTT]`. `<key>` is the connection key from the helper's last `k` record. UdonMQTT-Bridge sends keys as `<session>-<key>`: the session part stays the same across key rotations and changes when the helper restarts. On a new session part the manager logs `ONLINE`, publishes its presence and calls `_u_HelperReconnected` on every subscriber.

| Log line | Meaning |
|---|---|
| `[UdonMQTT] PING` | Heartbeat, about every 10 s: answer with a `k` record. |
| `[UdonMQTT] RESET` | A session started or ended: reset all state. |
| `[UdonMQTT] ONLINE` | The bridge client came online. |
| `[UdonMQTT] <key> PUB <topic> <data>` | Publish. |
| `[UdonMQTT] <key> PUBR <topic> <data>` | Publish, retained. |
| `[UdonMQTT] <key> SUB <id> <topic>` | Subscribe slot `id` to the topic. |
| `[UdonMQTT] <key> UNSUB <id>` | Unsubscribe slot `id`. |
| `[UdonMQTT] <key> RESUB <id> <topic>` | Move slot `id` to a new topic. |
| `[UdonMQTT] MACK <seq>` | MIDI frame `seq` accepted (repeated for a duplicate). |
| `[UdonMQTT] MNAK <seq>` | MIDI frame `seq` arrived incomplete or corrupt: send it again. |
| `[UdonMQTT] MRDY <seq> <id>` | Answer to MIDI query `id`: `seq` is the last accepted frame (-1 = none). |

Topics and payloads are written as text, one log byte per byte of plain text. Escapes keep every argument free of spaces, control characters and anything a reader could take for a line break (Unicode's mandatory breaks LF, VT, FF, CR, NEL, LS and PS), so one log line is always one command: `\\` backslash, `\s` space, `\n` `\r` `\t`, `\xHH` the other C0 controls, DEL and the C1 controls, `\u2028` `\u2029` the line and paragraph separators, `\e` an empty argument. Printable characters, Unicode included, stay as they are (VRChat writes its log as UTF-8). Example: `[UdonMQTT] k7q2-ab12cd34 PUB udonmqtt/lamp/state on\s(dimmed)`.

An idle world writes one `PING` about every 10 s plus one `MACK` per answer: about 0.7 KB of log a minute.

### Records (helper -> world)

Each line is a TB2 container: records back to back, for example `m88,11:hello world;m3,2:up;s7;`.

| Record | Meaning |
|---|---|
| `k<len>:<key>;` | Connection key / answer to `PING`. Starts the session; always sent on its own line. |
| `s<id>;` | Subscribe on slot `id` confirmed. |
| `r<id>;` | Resubscribe on slot `id` confirmed. |
| `u<id>;` | Slot `id` unsubscribed (also the answer to a refused subscription). |
| `m<id>,<len>:<payload>;` | Message for the topic subscribed on slot `id`. `len` counts UTF-16 units (0..4096); the length, not a separator, delimits the payload. |

Slots are 0..254; a line carries at most 64 records. The full wire reference is `Documentation~/TB2-Wire-Protocol.html`.

### MIDI frames (helper -> world)

The TB2 lines travel as UTF-8 bytes. A line is one or more frames; one frame is in flight until the world acknowledges it.

| Part | Message | Content |
|---|---|---|
| Header | Control Change | channel = `8 \| SOL<<2 \| EOL<<1 \| len>>7`, number = `seq` (0..127), value = `len & 127` (payload bytes in this frame, 0..255) |
| Data | Note On / Note Off | 19 payload bits per event: number (bits 0..6), velocity (7..13), channel (14..17), Note Off = bit 18. Bytes packed LSB first, the last event zero padded; `ceil(len*8/19)` events. |
| Trailer | Control Change | channel = `checksum>>14` (bit 3 clear), number = `checksum & 127`, value = `(checksum>>7) & 127` |
| Query | Control Change | channel bit 3 clear outside a frame, value = query id (0..127): the world answers `MRDY <last accepted seq> <id>` |

`checksum` is Fletcher-16 over `seq`, `flags` (`SOL<<1 | EOL`), `len` and the payload bytes. `SOL` starts a line, `EOL` completes it and hands it to the parser. A frame with the last accepted `seq` is a duplicate: acknowledged, not delivered.

VRChat's PortMidi adapter reads at most 128 events per rendered frame and overruns its buffer beyond that (the events of that read are lost, and VRChat's MIDI input can stay dead until the client restarts), so a helper must keep at most 128 unread events: UdonMQTT-Bridge sends frames of at most 64 events (147 payload bytes), one at a time. It resends on `MNAK`, and sends a query when a frame stays unanswered; the answer carries the query's id, so an answer to an older query never counts for a later frame. MIDI keeps the order of events, so the query reaches the world after every frame sent before it, also when a frame time hike delayed them: a frame its `MRDY` reports missing is lost and is sent again. The world writes nothing to its log while no frame is under way.

---

## Changes

### 2.9.0

- Setup guide with pictures (`Documentation~/Setup Guide.md`) and a demo scene (Package Manager > UdonMQTT > Samples).
- New example `UdonMQTTExampleStatus`: writes on a text whether this client is the bridge and whether UdonMQTT-Bridge is connected.

### 2.8.0

- MIDI is the only ingress: the base64 line decoder and the editor driver's base64 inject are gone.
- Editor driver: the `PUB`, `PUBR`, `SUB` and `RESUB` arguments of the log are decoded as escaped text (as written since 2.6.0); they were still read as base64, so play-mode publishes and subscriptions used undecoded topics.

### 2.7.0

- `UdonMQTTManager` has no `Update`: the ping/pong keepalive steps twice a second on a delayed event (`_u_KeepaliveTick`).

### 2.6.1

- Documentation: requirements (tested with Unity 6000.0.67f1 and `com.vrchat.worlds` 3.11.0-beta.1) and a compatibility table: 2.6 needs UdonMQTT-Bridge 1.6, and 1.6 needs 2.6. The inbound reference describes the TB2 records instead of the JSON of 1.x; the editor driver's Manual Container Inject; the log volume of an idle world. No change in behaviour.

### 2.6.0

Less log per message, for a client that is not slowed down by its own log. Needs UdonMQTT-Bridge 1.6.

- Topics and payloads of `PUB`, `PUBR`, `SUB` and `RESUB` are written as escaped text instead of base64 of UTF-16: about 1 log byte per byte of plain text instead of 2.7, and native `String.Replace` instead of a loop over the characters. Nothing in a line can be taken for a line break.
- MIDI: `MRDY` is only the answer to a query from the helper. An idle world wrote one `MRDY` per second before (3,600 lines an hour); now it writes nothing while no frame is under way. `UdonMQTTMidiIngress.readyIntervalSeconds` is gone.

### 2.5.1

- A restarted helper is recognized without a pong timeout: the manager compares the session part of the connection key (`<session>-<key>`, UdonMQTT-Bridge 1.5+) and on a change logs `ONLINE`, republishes its status and calls `_u_HelperReconnected` on every connection. Before, a helper restarted within the 15 s pong timeout left the world with subscriptions the new helper did not have. Untagged keys keep the 2.5.0 behaviour.
- Documentation: the loopMIDI setup with screenshots; UdonMQTT-Bridge 1.5 uses MIDI ingress by default.
- `MRDY` waits for a check a few rendered frames later and moves past every frame time hike in between. After a hike VRChat hands over the MIDI events that waited during it after the first frame, so an `MRDY` in that frame reported a frame missing that was about to arrive, and the helper resent it (the world dropped the duplicate).

### 2.5.0

- **MIDI ingress** (`UdonMQTTMidiIngress`): the helper app sends TB2 lines over a virtual MIDI port (VRChat started with `--midi=<port>`, UdonMQTT-Bridge 1.4+). Checked frames of at most 64 events, acknowledged in the log (`MACK` / `MNAK` / `MRDY`). The Manager prefab carries it on its new child `MIDI Ingress`. See [MIDI ingress in the world](#midi-ingress-in-the-world).
- `UdonMQTTManager._u_IngestContainer(string)`: feeds a decoded TB2 line from another ingress into the record parser (active ingress client only).
- `_u_MQTTSubscribe` accepts the slot's own requester again. Consumers re-subscribe in `_u_HelperReconnected`; before, that call was refused for the still-held slot, so a world needed a rejoin after a helper restart.

### 2.4.2

- The editor self test (`_EDITOR_TEST`) uses neutral player names. No change in behaviour.

### 2.4.1

- Comments and docs describe the code only. No change in behaviour.

### 2.4.0

- **Saved lists** (`persistOwnerSettings`): the instance owner's in-world lists and picks go to their PlayerData on every change and come back when that player owns the next instance from its start (`OnPlayerRestored`, applied only while no state was received, broadcast like any change). Keys `UdonMQTT.ingress` / `.phone` / `.masters` / `.ingressList`; `_u_Persists()` for panels; the inspector's live block shows the state.

### 2.3.0

- **Security manager**: the owner's pick is no longer locked to the editor whitelist by default (`ingressFromWhitelistOnly` OFF; ON hard-wires the bridge in the editor). The instance owner adds names to the ingress whitelist in-world (`_u_RequestWhitelistIngress`, 8, also names of players who have not joined yet). The **phone user** is its own role (`phoneUser`, `_u_RequestSetPhone` / `_u_RequestAutoPhone`, `_u_IsLocalPhone`, `_u_IsPhonePlayer`): the VR Phone's bot can be another client than the bridge. Two new network methods (`NetSetPhone`, `NetWhitelistIngress`), `NetState` carries the two new strings.
- **No shipped names**: the manager's `whitelistedUsers` default and the manager prefab carried two accounts; both are empty now. List your own bridge account.

### 2.2.0

- **UdonMQTTSecurityManager** + prefab: one active ingress client at a time, chosen automatically (the whitelisted player present longest) or by a manager; a kill switch; management by the instance owner, optionally by whitelisted masters (inspector toggle, default off); every change validated on every client against the calling player; late-joiner snapshot trusted only while a manager owns it; ownership refused to everyone else. Menu `OTT Labs -> UdonMQTT -> Add Security Manager To Scene`, custom inspector with configuration warnings and live state. `Documentation~/SECURITY.md` has the threat model.
- `UdonMQTTManager`: `securityManager` field, `IsAuthorized` / `HasSecurityManager`, `_u_IsIngressPlayer(player)` for relay receivers, `_u_IsWhitelisted(name)`; authorization can now start and stop at runtime (RESET + offline status, subscribers get `_u_MQTTUnsubscribedTopic`); whitelist names compared trimmed with U+2024 undone. Behaviour without a security manager is unchanged.
- Examples: the lamp bank relays to `Others` and its receiver accepts the ingress player only; its subscribe loop waits for authorization instead of giving up.
- Requires `com.vrchat.worlds` 3.8.1 or newer (Network Calling), which the examples already needed.
