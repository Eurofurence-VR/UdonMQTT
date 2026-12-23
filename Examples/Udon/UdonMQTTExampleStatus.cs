// UdonMQTT example: showing the state of the link.
// MIT licensed, see LICENSE in the package root.
//
// Writes one line of text: is this client the bridge, and is its session with
// UdonMQTT-Bridge up. Under it, how many lines came in over MIDI. It only reads
// the manager, so it needs no topic and no connection slot. Every client shows
// its own state; nothing is synced.

using TMPro;
using UdonSharp;
using UnityEngine;

[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class UdonMQTTExampleStatus : UdonSharpBehaviour
{
    [SerializeField, Tooltip("The UdonMQTT Manager in the scene")]
    private UdonMQTTManager mqttManager;
    [SerializeField, Tooltip("The manager's child MIDI Ingress. Optional, adds the number of lines received in VRChat.")]
    private UdonMQTTMidiIngress midiIngress;
    [SerializeField, Tooltip("Where the state is written")]
    private TextMeshPro statusText;
    [SerializeField, Tooltip("Seconds between two looks at the manager")]
    private float refreshSeconds = 1f;

    private string _shown = "";
    private bool _isRunning;
    private bool _isScheduled;

    private void OnEnable()
    {
        _isRunning = true;
        if (_isScheduled) return;
        _isScheduled = true;
        SendCustomEventDelayedSeconds(nameof(_Tick), refreshSeconds);
    }

    private void OnDisable()
    {
        _isRunning = false;
    }

    public void _Tick()
    {
        _isScheduled = false;
        if (!_isRunning) return;
        string text = _Compose();
        if (text != _shown)
        {
            _shown = text;
            if (statusText != null) statusText.text = text;
        }
        _isScheduled = true;
        SendCustomEventDelayedSeconds(nameof(_Tick), refreshSeconds);
    }

    private string _Compose()
    {
        if (mqttManager == null) return "<color=#FF9E80>No UdonMQTT Manager assigned</color>";
        // Without a security manager, the manager's object is switched off for everybody who is not on its whitelist.
        if (!mqttManager.gameObject.activeInHierarchy || !mqttManager.IsAuthorized)
            return "<color=#B0BEC5>This client is not the bridge</color>";
        string line = mqttManager.Online
            ? "<color=#69F0AE>Bridge connected</color>"
            : "<color=#FFD180>This client is the bridge, waiting for UdonMQTT-Bridge</color>";
        if (midiIngress != null && midiIngress.LinesOk > 0) line += "\nMIDI lines received: " + midiIngress.LinesOk;
        return line;
    }
}
