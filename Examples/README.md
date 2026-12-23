# UdonMQTT Examples

Two prefabs that between them show the whole consumer API, and a script that
shows the state of the link. Drag either prefab into a
scene next to a configured **UdonMQTT Manager**, assign the manager in the
inspector, and press Play.

Both keep working with no broker, no helper app and no MQTT at all, so they are
useful before any of that is set up.

| Prefab | Direction | Holds a slot | Wire |
|---|---|---|---|
| `MQTT Example Button` | publish | no | TS2 |
| `MQTT Example Lamp Bank` | subscribe | yes, slot 100 | TB2 |

---

## MQTT Example Button

A small plate you press with the use button. The press replicates to every
player through `ReceiveButtonState`, and on the one authorized client it
publishes a retained record.

Publishing consumes **no connection slot**, which is why this script has no
`connectionID`, no `mqttData` and no receive path.

Topic `udonmqtt/examples/button`, retained:

```
e<buttonID>,<state>          state 1 = on, 0 = off
```

Examples: `e0,1` then `e0,0`. One unframed record per message, no terminator and
no length prefix. That is TS2: one small record per message on a peer contract.

**With no manager assigned** it is still a fully working networked toggle with
late joiner catch up; only the publish is skipped. `_u_MQTTPublish` returns
`false` rather than logging when this client is not the authorized one, so turn
on `debugMode` to see each attempt.

Set `momentary` to publish a `0` release shortly after every press instead of
toggling.

## MQTT Example Lamp Bank

Four lamps driven by the broker. One message can set the whole bank, which is
the reason this demo uses TB2 rather than TS2.

Topic `udonmqtt/examples/lamps`, slot 100. A container is any number of records
concatenated, each terminated by a semicolon:

```
l<index>,<state>;            state 1 = on, 0 = off
c<index>,<r>,<g>,<b>;        channels 0..255, sets that lamp on colour
n<index>,<len>:<label>;      len = label.Length in UTF-16 units
```

One message setting the whole bank:

```
l0,1;c0,0,255,64;l1,1;c1,255,32,0;l2,0;l3,1;
```

The `n` record carries length prefixed text, so it may contain both commas and
semicolons. The parser walks by position with `IndexOf` and `Substring` and
never uses `Split`; a malformed record drops the rest of the line rather than
throwing.

Only the authorized client receives MQTT, so it relays each container to
everyone else. Without that relay every other player would see grey lamps
forever with a perfectly healthy broker.

**Before anything is received** the lamps sit at `unknownColor`, a third colour
that is deliberately neither on nor off, so "never heard from the helper" is not
confusable with "all lamps off".

`lampRenderers` may be left empty: the bank then takes its child renderers in
hierarchy order, so the prefab works on drop-in and survives adding or removing
lamps.

### The subscribe loop

Subscribing cannot succeed until the manager is authorized, online and past key
exchange, so it retries. The loop is a guarded delayed loop: a terminate flag
checked at the top and an armed guard so a second start cannot double the tick
rate. It stops on any of

- a successful subscribe,
- no manager assigned,
- the manager having disabled its own GameObject, which is how it marks every
  non authorized player and means this client can never subscribe,
- `maxSubscribeAttempts` reached.

Note that `_u_HelperReconnected` only fires after a connection was lost and came
back, never on a first connect, so it cannot rescue a client that never got one.

## UdonMQTTExampleStatus

A script without a prefab: it writes one line on a TextMeshPro text, "This
client is not the bridge", "This client is the bridge, waiting for
UdonMQTT-Bridge" or "Bridge connected", and below it the number of lines
received over MIDI. Give it the manager, optionally the manager's child
**MIDI Ingress**, and the text. It only reads `IsAuthorized` and `Online` of the
manager once a second, so it needs no topic and no slot, and every player sees
their own state. The demo scene has it on its board.

---

## Trying them without a broker

- **Editor MQTT Driver**, `OTT Labs -> UdonMQTT -> Editor MQTT Settings...`,
  connects to a real broker in Play Mode. Its Test Publish can also send
  straight into Udon with no connection at all.
- **`_EDITOR_TEST()`** on either behaviour runs a self contained smoke test. The
  lamp bank feeds itself a golden vector plus a truncated container, a non
  numeric index and an overlong length prefix, and must survive all of them.
  Both are idempotent.

## API coverage

| Member | Shown by |
|---|---|
| `_u_MQTTPublish(topic, data, retain)` | Button |
| `_u_MQTTSubscribe(connectionID, topic, this)` | Lamp Bank |
| `_u_MQTTDataReceived` + the `mqttData` variable | Lamp Bank |
| `_u_MQTTSubscribedTopic`, `_u_MQTTUnsubscribedTopic`, `_u_MQTTResubscribedTopic` | Lamp Bank |
| `_u_HelperReconnected` | Lamp Bank |

Three members are not exercised by either demo:

- `_u_MQTTResubscribe(connectionID, topic)` moves a slot you already hold to a
  new topic.
- `_u_MQTTUnsubscribe(connectionID, topic)` releases a slot. Its `topic`
  argument is ignored by the manager and exists only for symmetry.
- `_u_MD5Hash(text)` builds per player topics, the way VR Phone, SmartHome and
  KSP all do.

## Connection slots

The lamp bank uses slot 100. Slots are a plain 0..254 range with no registry;
255 is reserved for the helper key exchange and is never subscribable. Change
`connectionID` if something else in your world already uses 100.
