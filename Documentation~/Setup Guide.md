# Setting up UdonMQTT in a world

UdonMQTT connects a VRChat world to an MQTT broker. This guide goes from an empty world project to a lamp that is switched over MQTT: first in the Unity editor, then in VRChat.

![The demo scene in play mode](images/mqtt-scene-playing.png)

**In a hurry?** The finished result comes with the package. Do step 1, then open **Window > Package Manager > UdonMQTT > Samples** and click **Import** (1). Unity puts the scene into `Assets/Samples/UdonMQTT`. Continue with [step 5](#5-test-it-in-the-editor).

<img src="images/mqtt-sample.png" width="620" alt="The demo scene in the Package Manager">

**You need**

- a world project made with VCC or ALCOM
- an MQTT broker, for example [Mosquitto](https://mosquitto.org/download/) on your own PC
- for VRChat itself: a Windows PC, where one account runs UdonMQTT-Bridge next to the game

## 1. Install the package

Open https://eurofurence-vr.github.io/vpm/ and click **Add to VRChat Creator Companion** (1). VCC shows the repository: confirm with **I Understand, Add Repository**. Then open your world project with **Manage Project** and click **+** beside **UdonMQTT**. You need the installer of UdonMQTT-Bridge (2) for step 6; UdonMQTT-VRPhone (3) belongs to the [VR Phone](https://github.com/Eurofurence-VR/VR-Phone-World-Edition/blob/main/Documentation~/Setup%20Guide.md).

<img src="images/listing-page.png" width="480" alt="The download page">

Then choose **Window > TextMeshPro > Import TMP Essential Resources** and click **Import**. This is needed once in every project: without it texts stay invisible, and Unity 6 shows red errors.

## 2. Place the UdonMQTT Manager

In the Project window open **Packages > UdonMQTT > Prefabs** and drag **UdonMQTT Manager** into the scene.

![The prefabs in the Project window](images/mqtt-folder.png)

Select it and fill in:

<img src="images/mqtt-manager.png" width="480" alt="Inspector of the UdonMQTT Manager">

| | Field | What to enter |
|---|---|---|
| 1 | Manager World Id | A name for this world, without spaces or `/`. It tells several worlds on one broker apart. |
| 2 | Whitelisted Users | The VRChat display name of the account that runs UdonMQTT-Bridge, exactly as VRChat shows it. For everybody else the manager stays off. |
| 3 | Security Manager | Comes with step 3. |

The child object **MIDI Ingress** needs no settings.

## 3. Add the Security Manager (optional)

Choose **OTT Labs > UdonMQTT > Add Security Manager To Scene**. It makes sure that only one whitelisted account is the bridge at a time, and lets the instance owner change that in the world.

<img src="images/mqtt-security.png" width="500" alt="Inspector of the UdonMQTT Security Manager">

| | Field | Meaning |
|---|---|---|
| 1 | Auto Select Ingress | On: the whitelisted player who has been in the instance longest is the bridge. |
| 2 | Ingress From Whitelist Only | On: a manager in the world can only choose whitelisted players. |
| 3 | Phone User | Only for the VR Phone, when the phone account is not the bridge account. |
| 4 | Wire into the UdonMQTT Managers in this scene | Click it if the manager's **Security Manager** field is empty. |

## 4. Add the examples

Drag **MQTT Example Button** and **MQTT Example Lamp Bank** from **Packages > UdonMQTT > Examples > Prefabs** into the scene, and assign the **UdonMQTT Manager** (1) in both.

<img src="images/mqtt-button.png" width="400" alt="Inspector of the example button"> <img src="images/mqtt-lamps.png" width="400" alt="Inspector of the example lamp bank">

| | Field | Meaning |
|---|---|---|
| 1 | Mqtt Manager | The manager of step 2. |
| 2 | Mqtt Topic | The button sends to its topic, the lamps listen to theirs. |
| 3 | Connection ID | Every script that listens needs a number of its own, from 0 to 254. Sending needs none. |

The demo scene looks like this. Its **Status Display** shows the state of the link on the board; the script is `UdonMQTTExampleStatus` from the same examples.

<img src="images/mqtt-hierarchy.png" width="380" alt="Hierarchy of the demo scene">

## 5. Test it in the editor

In play mode the editor talks to the broker itself. You need neither VRChat nor UdonMQTT-Bridge for this.

**The player's name.** Open **VRChat SDK > ClientSim** and set **Local Player Name** (1) to a name on the manager's whitelist. Otherwise your test player is not the bridge, and nothing is sent.

<img src="images/clientsim-settings.png" width="480" alt="ClientSim settings">

**The broker.** Open **OTT Labs > UdonMQTT > Editor MQTT Settings**, enter the broker (1) and, if it wants one, the login (2). Click **Save** and press **Play**.

<img src="images/mqtt-settings-playing.png" width="480" alt="Editor MQTT settings in play mode">

The window shows **Connected**, and the lamp bank appears under **Active Subscriptions** (5) within about ten seconds. Now switch the lamps: enter topic and payload (3) and click **Publish** (4).

| Topic | Payload |
|---|---|
| `udonmqtt/examples/lamps` | `l0,1;c0,0,255,64;l1,1;c1,255,32,0;l2,0;l3,1;` |

![Button pressed, lamps switched](images/mqtt-examples-playing.png)

Pressing the button in the scene sends `e0,1` or `e0,0` to `udonmqtt/examples/button`. To watch it, use any MQTT client:

```
mosquitto_sub -h 127.0.0.1 -t "udonmqtt/#" -v
```

> A new project takes over MQTT settings that an older UdonMQTT version stored for all Unity projects on the PC. Check host and login before you press Play or share a picture of this window.

## 6. Run it in VRChat

On the PC where the bridge account plays:

1. Install [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html) and create a port named `UdonMQTT`.

   <img src="images/loopmidi-port.png" width="480" alt="loopMIDI: the UdonMQTT port">

2. On its **Advanced** tab switch **Feedback-Detection** off. Otherwise loopMIDI mutes the port as soon as there is traffic.

   <img src="images/loopmidi-feedback-off.png" width="480" alt="loopMIDI: feedback detection off">

3. Install UdonMQTT-Bridge, open its **Settings** tab, fill in the fields and click **Save** (4), then **Start**.

   <img src="images/bridge-settings.png" width="620" alt="UdonMQTT-Bridge settings">

   | | Field | What to enter |
   |---|---|---|
   | 1 | Broker Address, Port, Username, Password | Your broker. **Test Connection** checks it. |
   | 2 | Base Topic | `udonmqtt`. The world can only use topics that start with it. |
   | 3 | MIDI Port | `UdonMQTT`, the port of loopMIDI. |

4. Start VRChat with the launch option `--midi=UdonMQTT` and join the world with the bridge account.

When everything runs, all four lamps on the **Status** tab are green:

<img src="images/bridge-status.png" width="620" alt="UdonMQTT-Bridge status">

## When it does not work

The notice board in the demo scene shows the state. Your own world can show the same with the script `UdonMQTTExampleStatus`: give it the manager and a TextMeshPro text.

| You see | Do this |
|---|---|
| "This client is not the bridge" | The player's name is not on the whitelist (step 2), or another whitelisted player is the bridge. In the editor: check **Local Player Name** (step 5). |
| "This client is the bridge, waiting for UdonMQTT-Bridge" | In VRChat: start UdonMQTT-Bridge and check that VRChat runs with `--midi=UdonMQTT`. In the editor: the broker is not reachable. |
| "Bridge connected", but the lamps do not react | Compare the topic letter by letter. It must start with the Base Topic. |
| MIDI Port Found: No | loopMIDI is not running, or the port has another name. |
| Two scripts disturb each other | They have the same Connection ID. |
