# UdonMQTT

MQTT integration for VRChat worlds via UdonSharp. Bridges a real MQTT broker into a VRChat world -- commands leave via the Unity log file, messages arrive via keyboard stream or MIDI -- with a full in-Editor driver for testing without leaving Unity.

**Requirements:** Unity 2022.3 or Unity 6 (tested with 6000.0.67f1), `com.vrchat.worlds` 3.8.1 or newer (tested with 3.11.0-beta.1), and UdonMQTT-Bridge 1.6 or newer as the helper app (see [Compatibility](#compatibility)).

---

## Architecture

```
VRChat World (Udon)  --log file-->  Helper App  <-MQTT->  Broker
VRChat World (Udon)  <-keyboard--  Helper App   (opt-in, scripting define UDONMQTT_KEYBOARD_INGRESS)
VRChat World (Udon)  <---MIDI----  Helper App   (2.5, VRChat started with --midi=<port>)
```

VRChat does not allow outbound network connections from Udon. UdonMQTT works around this using two separate channels:

- **Egress (Udon -> Broker):** `UdonMQTTManager` writes structured commands to the Unity log (`Debug.Log`) using the `[UdonMQTT]` prefix. The helper app tails the Unity log file and executes the corresponding MQTT operations.
- **Keyboard ingress (opt-in since 2.7):** in a world built with the scripting define `UDONMQTT_KEYBOARD_INGRESS` the helper app can type base64-encoded TB2 lines into the VRChat window. `UdonMQTTManager` then reads `Input.inputString` each frame, accumulates characters until a `|`, then decodes and dispatches the records. See [Keyboard ingress](#6-keyboard-ingress-opt-in-27).
- **MIDI ingress (2.5):** the helper app sends TB2 lines as framed Note On / Note Off / Control Change events over a virtual MIDI port. `UdonMQTTMidiIngress` reassembles them and hands each line to the manager's record parser. MIDI is the default and, without the keyboard define, the only ingress; UdonMQTT-Bridge sends over MIDI by default since 1.5 and builds without keyboard ingress since 1.7. See [MIDI ingress](#5-midi-ingress-25).

Without the keyboard define nothing of UdonMQTT runs per frame: MIDI events arrive as callbacks, and a delayed event steps the ping/pong keepalive twice a second.

The helper app must be running on the same machine as VRChat.

---

## Components

| Component | Description |
|---|---|
| `UdonMQTTManager` (Udon) | Core runtime. Writes commands to the Unity log (egress), parses the TB2 lines of the ingress (MIDI; the keyboard stream with `UDONMQTT_KEYBOARD_INGRESS`), handles ping/pong keepalive, and dispatches messages to subscriber scripts. |
| `UdonMQTTEditorDriver` (Editor) | In-Editor MQTT client. Connects to a real broker during Play Mode, intercepts `[UdonMQTT]` log lines, and sends responses directly into `UdonMQTTManager` -- no helper app needed for testing. |
| `UdonMQTT Manager.prefab` | Pre-configured prefab with `UdonMQTTManager` ready to drop into a scene. Since 2.5 its child `MIDI Ingress` carries the MIDI receiver. |
| `UdonMQTTMidiIngress` (Udon, 2.5) | Receives TB2 lines over MIDI (with a VRC Midi Listener on the same object), checks every frame, acknowledges it in the log and feeds complete lines to `UdonMQTTManager._u_IngestContainer`. Only the active ingress client listens. |
| `UdonMQTTSecurityManager` (Udon, 2.2) | Optional. Decides which ONE whitelisted player is the active ingress (bridge) and who may change that in-world: the instance owner, plus whitelisted masters when enabled. Validates every change on every client. See [Security manager](#4-security-manager-optional-22) and `Documentation~/SECURITY.md`. |
| `UdonMQTT Security Manager.prefab` | The security manager, ready to drop in (`OTT Labs -> UdonMQTT -> Add Security Manager To Scene` adds and wires it). |

---

## Setup

### 1. Place the prefab

Drop **UdonMQTT Manager.prefab** into your scene. Configure the inspector:

| Field | Description |
|---|---|
| `managerTopicPrefix` | MQTT topic prefix for manager status messages. Online/offline presence is published to `<prefix>/<managerWorldId>/<md5(display name)>` with payload keys `status`, `managerWorldId`, `time` (the player is identified only by the md5 hash in the topic, never by plain name). Default: `udonmqtt/manager` |
| `managerWorldId` | Unique identifier for this world/deployment (e.g. `ef2026`). Must match the helper app config. No spaces or special characters. |
| `whitelistedUsers` | VRChat display names of players allowed to drive the MQTT connection. Without a security manager every one of them that is present is active at the same time; with one, exactly one of them is. Compared trimmed, "." and U+2024 equal. |
| `securityManager` | Optional (2.2): the `UdonMQTTSecurityManager` in the scene. See step 4. |
| `debugMode` | Enables verbose logging. |

### 2. Run the helper app

The helper app must be configured with the same `managerWorldId` and MQTT broker credentials, and must be running on the same machine as VRChat.

#### Compatibility

World package and helper app change their log format together, so a world needs a matching UdonMQTT-Bridge:

| UdonMQTT (world) | UdonMQTT-Bridge |
|---|---|
| 2.7 | 1.6 or newer. Typed lines need the world's `UDONMQTT_KEYBOARD_INGRESS` define and, from Bridge 1.7, a bridge built with `-p:KeyboardIngress=true`. |
| 2.6 | 1.6 or newer. Reads the escaped-text log arguments and answers the MIDI queries of 2.6. |
| 2.5 | 1.4 or 1.5 (MIDI ingress). Recovery after a quick helper restart needs 2.5.1 with 1.5. |
| 2.0 - 2.4 | 1.0 - 1.5, keyboard ingress (on 1.4 and 1.5 `IngressMode` `keyboard`). |

UdonMQTT-Bridge 1.6 and newer do not read the base64 log arguments of worlds before 2.6, and older bridges do not read the escaped text of 2.6 and newer.

### 3. Authorization

Only players listed in `whitelistedUsers` will have an active `UdonMQTTManager`. Without a security manager the GameObject is disabled on join for all other players, and every whitelisted player present is a bridge at the same time. With a security manager (below) the object stays active for everyone and exactly one whitelisted client is the bridge; the role moves when that player leaves or a manager chooses another.

### 4. Security manager (optional, 2.2)

`OTT Labs -> UdonMQTT -> Add Security Manager To Scene` drops **UdonMQTT Security Manager.prefab** into the scene and sets `securityManager` on every `UdonMQTTManager` in it (or do both by hand). Inspector:

| Field | Description |
|---|---|
| `ingressWhitelist` | Players whose client may be the ingress. Empty = the `whitelistedUsers` of the registered managers. |
| `autoSelectIngress` | While no manager has chosen, the whitelisted player who has been in the instance longest is the ingress (one client at a time). Off = nobody until a manager chooses. |
| `ingressFromWhitelistOnly` | **Off (default): a manager picks any present player in-world; the lists only seed the automatic choice.** On: the pick is locked to the whitelisted players too (the bridge is hard-wired in the editor). |
| `phoneUser` | Optional (2.3). The display name of the client that is the VR Phone (the bot in the phone's station) when that is not the bridge. Empty = the phone is whoever bridges. A manager SETs another name in-world (any present or absent player; a listed one under the lock), AUTO returns to this. |
| `persistOwnerSettings` | Off (default). On (2.4): the instance owner's in-world lists and picks (ingress list, master list, SET bridge, SET phone) are saved in their PlayerData (VRChat persistence) whenever they change, and applied again when that same player owns the next instance from its start. Nobody else applies a save; the kill switch is not saved. Needs `com.vrchat.worlds` 3.7.4 or newer. |
| `allowWhitelistedMasters` | **Off (default): only the instance owner manages.** On: the instance master manages too, but only while their name is on the master whitelist. `isMaster` alone is never trusted. |
| `masterWhitelist` | The masters trusted while the toggle is on. The instance owner can add more in-world (not kept between instances). |

Who may manage in-world: the **instance owner** always (VRChat sets `isInstanceOwner` only in Invite / Invite+ / Friends / Friends+ instances; in Public and Group instances nobody is the owner); a **whitelisted master** when the toggle is on. Managers can choose the ingress player, switch back to automatic, switch the ingress off (kill switch) and, the instance owner only, add or remove whitelisted masters. Every client validates every change itself against `NetworkCalling.CallingPlayer`; the synced copy of the state is a late-joiner snapshot that is applied only while a manager owns the object. Nothing in it can be changed over MQTT. The threat model and its sources are in `Documentation~/SECURITY.md`.

Panels talk to it through its `_u_` API: `_u_CanLocalManage()`, `_u_LocalRole()` (0 player, 1 master, 2 trusted master, 3 instance owner), `_u_GetIngressName()` / `_u_GetIngressPlayerId()` / `_u_GetIngressSource()` (0 OFF, 1 NONE, 2 AUTO, 3 SET), `_u_GetEnabled()`, `_u_RequestSetIngress(name)`, `_u_RequestAutoIngress()`, `_u_RequestSetEnabled(bool)`, `_u_RequestWhitelistMaster(name, add)`, `_u_IsMasterWhitelisted(name)`, `_u_RuntimeMasterCount()` / `_u_RuntimeMasterAt(i)`, `_u_StaticMasterCount()` / `_u_StaticMasterAt(i)`, `_u_InstanceOwnerName()`, `_u_MasterName()`. Since 2.3: `_u_RequestSetPhone(name)` / `_u_RequestAutoPhone()`, `_u_GetPhoneName()` / `_u_GetPhonePlayerId()` (-1 while absent) / `_u_GetPhoneSource()` (0 BRIDGE, 1 SET, 2 FIXED) / `_u_GetPhoneUser()`, `_u_IsLocalPhone()` / `_u_IsPhonePlayer(player)`, `_u_RequestWhitelistIngress(name, add)`, `_u_IsIngressCandidate(name)`, `_u_StaticIngressCount()` / `_u_StaticIngressAt(i)` (the inspector names, this object's or the managers'), `_u_RuntimeIngressCount()` / `_u_RuntimeIngressAt(i)`. `_u_RegisterListener(this)` delivers `_u_SecurityChanged` whenever the ingress or the phone may have moved. The requests return `false` when the local player may not.

**Lists and names (2.3).** The inspector lists are the pre-whitelist. The instance owner adds names on top in-world (`_u_RequestWhitelistIngress`, 8 at most, not kept between instances), including names of players who have not joined yet, so a bot that arrives later is picked by AUTO or allowed under the lock. The lock `ingressFromWhitelistOnly` is the only thing that makes the lists exclusive. The package ships no names: the manager's `whitelistedUsers` default is empty (a shipped name could bridge into every world that kept the default).

### 5. MIDI ingress (2.5)

Faster than the keyboard channel (one frame of up to 147 bytes per rendered frame: about 2.7 KB/s at 20 fps, 13-17 KB/s unlocked, against about 600 B/s of the keyboard budget). Nothing to do in a world that uses the Manager prefab: its child `MIDI Ingress` holds `UdonMQTTMidiIngress` and a VRC Midi Listener (Note On, Note Off, CC) pointing at it. A manager built by hand needs the same pair on any object; `mqttManager` may stay empty when that object sits under the manager.

UdonMQTT-Bridge sends over MIDI by default (`IngressMode` `midi`, `MidiDeviceName` `UdonMQTT`); this package needs Bridge 1.6 or newer ([Compatibility](#compatibility)). On the bridge machine:

1. Install [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html). On its **Setup** tab type `UdonMQTT` as the new port name (1) and click **+** (2); the port appears in the list (3).

   ![loopMIDI Setup tab: the UdonMQTT port](Documentation~/images/loopmidi-port.png)

2. On the **Advanced** tab untick **Feedback-Detection**. Under the bridge's traffic it mutes the port, and every frame is lost until the port is unmuted.

   ![loopMIDI Advanced tab: Feedback-Detection off](Documentation~/images/loopmidi-feedback-off.png)

3. Start VRChat with `--midi=UdonMQTT` (VRChat opens the first MIDI input whose name contains that text).
4. Start UdonMQTT-Bridge. A world built with the keyboard define reads typed lines as well ([Keyboard ingress](#6-keyboard-ingress-opt-in-27)); a bridge with keyboard ingress types only with `IngressMode` `keyboard` or with its opt-in `MidiFallbackToKeyboard`.

| Field | Description |
|---|---|
| `mqttManager` | The manager that gets the lines. Empty = the manager this object sits under. |
| `debugMode` | Logs every frame problem and every line. |

Read-only counters for panels: `FramesOk`, `FramesBad`, `FramesDuplicate`, `LinesOk`, `LinesBad`, `BytesOk`, `LastLineBytes`, `LastSeq`.

### 6. Keyboard ingress (opt-in, 2.7)

The keyboard reader is compiled in only with the scripting define `UDONMQTT_KEYBOARD_INGRESS` (**Project Settings -> Player -> Scripting Define Symbols** of the PC platform; UdonSharp compiles with the project's defines). With it, `UdonMQTTManager` has an `Update` that reads `Input.inputString` every frame and steps the keepalive; without it, typed text never reaches the manager and nothing of it runs per frame. MIDI ingress works either way. The bridge must be able to type too: UdonMQTT-Bridge 1.7 and newer only when built with `-p:KeyboardIngress=true`, set to `IngressMode` `keyboard`.

---

## In-Editor Testing

The **Editor MQTT Driver** (`OTT Labs -> UdonMQTT -> Editor MQTT Settings...`) connects to a real MQTT broker during Unity Play Mode, eliminating the need for the helper app during development.

### Connection settings

Configure host, port, TLS, and credentials in the settings window. Settings are saved to `EditorPrefs` and persist between sessions. Changes take effect on the next Play Mode entry.

### Scenario testing tools

| Tool | What it does |
|---|---|
| **Connection Flap** | Repeatedly force-drops and reconnects to stress-test reconnect handling in your subscriber scripts. Configurable drop count and connected duration. |
| **Message Blackhole** | Silently discards all incoming MQTT messages before they reach Udon, without disconnecting. Useful for testing stale-state handling. |
| **Ping Timeout Simulation** | Suppresses the editor's PING response so Udon never receives the session key. Simulates an unresponsive helper app or bridge timeout. |
| **Manual Container Inject** | Injects a TB2 container (records such as `m<id>,<len>:<payload>;`) directly into `UdonMQTTManager`, bypassing MQTT entirely; "Treat as base64 line" (keyboard builds only) runs the full keyboard decode path instead. Quick-fill buttons for `msg`, `key`, `sub-ok`, `unsub-ok` and a 16-record batch, plus an inject to one subscription ID. |
| **Test Publish** | Publishes a message to any topic from the editor. "Publish (no connection)" sends directly into Udon without going through the broker. |
| **Active Subscriptions** | Live view of all topic filters and their connection IDs. |

The driver auto-reconnects with exponential backoff (2s-60s) on unexpected disconnection and resubscribes all active topics after reconnect.

---

## Using UdonMQTT in your own scripts

Call the following methods on `UdonMQTTManager` from any `UdonSharpBehaviour`. All methods are no-ops if the local player is not authorized or the connection is not yet established.

### Subscribe

```csharp
bool ok = mqttManager._u_MQTTSubscribe(connectionID, topic, this);
```

- `connectionID` -- an integer slot (0-254). Each subscription occupies one slot.
- `topic` -- MQTT topic string (broker-side wildcards `+` and `#` are supported).
- Returns `true` if the subscribe command was sent.

Your script receives the following events from `UdonMQTTManager`:

| Event | When |
|---|---|
| `_u_MQTTSubscribedTopic` | Broker confirmed subscription. |
| `_u_MQTTDataReceived` | A message arrived. Read `mqttData` (string) from the program variable. |
| `_u_MQTTUnsubscribedTopic` | Broker confirmed unsubscription. Also sent (2.2) to every subscriber when this client stops being the ingress: the slot is void, subscribe again once `IsAuthorized` is true again. |
| `_u_MQTTResubscribedTopic` | Resubscription confirmed after `_u_MQTTResubscribe`. |
| `_u_HelperReconnected` | Helper app reconnected after a lost connection, or a restarted helper took over (2.5.1). Its subscriptions are gone: re-issue them here. |

### Authorization at runtime (2.2)

- `mqttManager.IsAuthorized` -- true while this client is the active ingress. With a security manager it can change at any time, so poll it (or register with the security manager for `_u_SecurityChanged`) instead of checking once in `Start`. `mqttManager.HasSecurityManager` tells which mode the world runs in.
- `mqttManager._u_IsIngressPlayer(player)` -- for scripts that relay received MQTT data to the other players with a network event: in the `[NetworkCallable]` receiver, drop the event unless `_u_IsIngressPlayer(NetworkCalling.CallingPlayer)` is true. Any client can send any network event; this check is what makes relayed MQTT data trustworthy. Apply the data locally on the sending client and relay to `Others` (the lamp bank example shows the pattern). Without a security manager every whitelisted player passes the check.
- Keep every local-only public method `_`-prefixed, so a legacy `SendCustomNetworkEvent` from another client cannot invoke it.

### Resubscribe (change topic on an existing slot)

```csharp
bool ok = mqttManager._u_MQTTResubscribe(connectionID, newTopic);
```

### Publish

```csharp
bool ok = mqttManager._u_MQTTPublish(topic, data, retain);
```

- `retain` -- if `true`, the broker stores the message and delivers it to future subscribers.
- Returns `true` if the command was sent (does not confirm broker receipt).

### Unsubscribe

```csharp
bool ok = mqttManager._u_MQTTUnsubscribe(connectionID, topic);
```

---

## Protocol reference

This section is for helper app authors.

### Outbound commands (Udon -> helper, via Unity log)

All log lines start with `[UdonMQTT]`. `<key>` is the connection key from the helper's last `k` record. UdonMQTT-Bridge 1.5+ sends `<session>-<key>`: the session part stays the same across key rotations and changes when the helper restarts. On a new session part the manager logs `ONLINE`, republishes its status and calls `_u_HelperReconnected` on every connection, so the consumers subscribe again with the new helper (2.5.1).

| Log line | Meaning |
|---|---|
| `[UdonMQTT] PING` | Heartbeat -- respond with the session key. |
| `[UdonMQTT] RESET` | Session started or ended -- reset all state. |
| `[UdonMQTT] ONLINE` | Authorized player came online. |
| `[UdonMQTT] <key> PUB <topic> <data>` | Publish (no retain). |
| `[UdonMQTT] <key> PUBR <topic> <data>` | Publish with retain. |
| `[UdonMQTT] <key> SUB <id> <topic>` | Subscribe slot `id` to topic. |
| `[UdonMQTT] <key> UNSUB <id>` | Unsubscribe slot `id`. |
| `[UdonMQTT] <key> RESUB <id> <topic>` | Move slot `id` to a new topic. |
| `[UdonMQTT] MACK <seq>` | MIDI frame `seq` accepted (repeated for a duplicate). |
| `[UdonMQTT] MNAK <seq>` | MIDI frame `seq` arrived incomplete or corrupt -- send it again. |
| `[UdonMQTT] MRDY <seq> <id>` | Answer to MIDI query `id`: `seq` is the last accepted frame (-1 = none). |

Topics and payloads are written as text, one log byte per byte of plain text. Escapes keep every argument free of spaces, control characters and anything a reader could take for a line break (Unicode's mandatory breaks LF, VT, FF, CR, NEL, LS and PS), so one log line is always one command: `\\` backslash, `\s` space, `\n` `\r` `\t`, `\xHH` the other C0 controls, DEL and the C1 controls, `\u2028` `\u2029` the line and paragraph separators, `\e` an empty argument. Printable characters, Unicode included, stay as they are (VRChat writes its log as UTF-8). Example: `[UdonMQTT] k7q2-ab12cd34 PUB udonmqtt/lamp/state on\s(dimmed)`.

An idle world writes one `PING` about every 10 s, plus one `MACK` per pong when the helper answers over MIDI: about 0.7 KB of log a minute.

### Inbound records (helper -> Udon, via keyboard stream)

Typed only into a world built with `UDONMQTT_KEYBOARD_INGRESS`. The records are the same on the MIDI channel below, which carries them as UTF-8 bytes instead of base64.

Each line is the base64 of a UTF-8 TB2 container, ended by `|`. The terminator is printable and outside the base64 alphabet, so it can never submit VRChat UI. A container is TB2 records back to back, for example `m88,11:hello world;m3,2:up;s7;`.

| Record | Meaning |
|---|---|
| `k<len>:<key>;` | Connection key / PING response. Triggers online state; always sent on its own line. |
| `s<id>;` | Subscribe on slot `id` confirmed. |
| `r<id>;` | Resubscribe on slot `id` confirmed. |
| `u<id>;` | Unsubscribe on slot `id` confirmed. |
| `m<id>,<len>:<payload>;` | Message for the topic subscribed on slot `id`. `len` counts UTF-16 units (0..4096); the length, not a separator, delimits the payload. |

Slots are 0..254; a line carries at most 64 records. The authoritative wire reference is `Documentation~/TB2-Wire-Protocol.html`.

### Inbound frames (helper -> Udon, via MIDI, 2.5)

The MIDI channel carries the same TB2 lines as UTF-8 bytes (no base64). A line is one or more frames; one frame is in flight until the world acknowledges it.

| Part | Message | Content |
|---|---|---|
| Header | Control Change | channel = `8 \| SOL<<2 \| EOL<<1 \| len>>7`, number = `seq` (0..127), value = `len & 127` (payload bytes in this frame, 0..255) |
| Data | Note On / Note Off | 19 payload bits per event: number (bits 0..6), velocity (7..13), channel (14..17), Note Off = bit 18. Bytes packed LSB first, the last event zero padded; `ceil(len*8/19)` events. |
| Trailer | Control Change | channel = `checksum>>14` (bit 3 clear), number = `checksum & 127`, value = `(checksum>>7) & 127` |
| Query | Control Change | channel bit 3 clear outside a frame, value = query id (0..127): the world answers `MRDY <last accepted seq> <id>` |

`checksum` is Fletcher-16 over `seq`, `flags` (`SOL<<1 | EOL`), `len` and the payload bytes. `SOL` starts a line, `EOL` completes it and hands it to the parser. A frame with the last accepted `seq` is a duplicate: acknowledged, not delivered. VRChat's PortMidi adapter reads at most 128 events per rendered frame and overruns its buffer beyond that (the events of that read are lost and VRChat's MIDI input can stay dead until the client restarts), so a helper must keep at most 128 unread events: UdonMQTT-Bridge sends frames of at most 64 events (147 payload bytes), one at a time. It resends on `MNAK`, and asks with a query when a frame stays unanswered; the answer carries the query's id, so an answer to an older query never counts for a later frame. MIDI keeps the order of events, so the query reaches the world after every frame sent before it, also when a frame time hike delayed them: a frame its `MRDY` reports missing is lost and is sent again. The world writes nothing to its log while no frame is under way.

---

## Changes

### 2.7.0

MIDI only by default.

- Keyboard ingress is compiled in only with the scripting define `UDONMQTT_KEYBOARD_INGRESS`. Without it `UdonMQTTManager` has no `Update`: the ping/pong keepalive steps twice a second on a delayed event (`_u_KeepaliveTick`), and the base64 decoder is left out. With it, `Update` reads `Input.inputString` and steps the keepalive as before. A world that receives typed lines needs the define after this update.
- Editor driver: the base64 line inject is offered in keyboard builds only.
- UdonMQTT-Bridge 1.7 likewise builds without keyboard ingress unless asked to.

### 2.6.1

- Documentation: requirements (tested with Unity 6000.0.67f1 and `com.vrchat.worlds` 3.11.0-beta.1) and a compatibility table: 2.6 needs UdonMQTT-Bridge 1.6, and 1.6 needs 2.6. The keyboard ingress reference describes the TB2 records instead of the JSON of 1.x; the editor driver's Manual Container Inject; the log volume of an idle world. No change in behaviour.

### 2.6.0

Less log per message, for a client that is not slowed down by its own log. Needs UdonMQTT-Bridge 1.6.

- Topics and payloads of `PUB`, `PUBR`, `SUB` and `RESUB` are written as escaped text instead of base64 of UTF-16: about 1 log byte per byte of plain text instead of 2.7, and native `String.Replace` instead of a loop over the characters. Nothing in a line can be taken for a line break.
- MIDI: `MRDY` is only the answer to a query from the helper. An idle world wrote one `MRDY` per second before (3,600 lines an hour); now it writes nothing while no frame is under way. `UdonMQTTMidiIngress.readyIntervalSeconds` is gone.

### 2.5.1

- A restarted helper is recognized without a pong timeout: the manager compares the session part of the connection key (`<session>-<key>`, UdonMQTT-Bridge 1.5+) and on a change logs `ONLINE`, republishes its status and calls `_u_HelperReconnected` on every connection. Before, a helper restarted within the 15 s pong timeout left the world with subscriptions the new helper did not have. Untagged keys keep the 2.5.0 behaviour.
- Documentation: the loopMIDI setup with screenshots; UdonMQTT-Bridge 1.5 uses MIDI ingress by default.
- `MRDY` waits for a check a few rendered frames later and moves past every frame time hike in between. After a hike VRChat hands over the MIDI events that waited during it after the first frame, so an `MRDY` in that frame reported a frame missing that was about to arrive, and the helper resent it (the world dropped the duplicate).

### 2.5.0

- **MIDI ingress** (`UdonMQTTMidiIngress`): the helper app can send TB2 lines over a virtual MIDI port instead of typing them (VRChat started with `--midi=<port>`, UdonMQTT-Bridge 1.4+ with `IngressMode` `midi`). Checked frames of at most 64 events, acknowledged in the log (`MACK` / `MNAK` / `MRDY`). The Manager prefab carries it on its new child `MIDI Ingress`; the keyboard channel stays open. See [MIDI ingress](#5-midi-ingress-25).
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
