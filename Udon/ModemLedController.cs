using UdonSharp;
using UnityEngine;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

[
    UdonBehaviourSyncMode(BehaviourSyncMode.Manual),
    DefaultExecutionOrder(9999), // Ensure this runs after the MQTT Manager
]
public class ModemLedController : UdonSharpBehaviour
{
    [Header("Target")]
    [SerializeField, Tooltip("Renderer that uses the modem LED shader")]
    public Renderer targetRenderer;
    [Tooltip("Which material index on the renderer uses the modem LED shader")]
    public int materialIndex = 0;

    [Header("Audio")]
    [SerializeField, Tooltip("Audio source that plays the modem sound")]
    private AudioSource _audioSource;

    [Header("Global LED Settings")]
    [Range(0f, 20f)]
    public float ledGlobalIntensity = 2f;      // _LEDGlobalIntensity
    [Range(0.001f, 1f)]
    public float ledSoftness = 0.35f;          // _LEDSoftness

    [Header("RD")]
    public bool RD_On = false;
    public float RD_BlinkFreq = 0f;
    public Color RD_Color = Color.green;

    [Header("TD")]
    public bool TD_On = false;
    public float TD_BlinkFreq = 0f;
    public Color TD_Color = Color.green;

    [Header("CD")]
    public bool CD_On = false;
    public float CD_BlinkFreq = 0f;
    public Color CD_Color = Color.green;

    [Header("OH")]
    public bool OH_On = false;
    public float OH_BlinkFreq = 0f;
    public Color OH_Color = Color.green;

    [Header("AA")]
    public bool AA_On = false;
    public float AA_BlinkFreq = 0f;
    public Color AA_Color = Color.green;

    [Header("HS")]
    public bool HS_On = false;
    public float HS_BlinkFreq = 0f;
    public Color HS_Color = Color.green;

    [Header("DTR")]
    public bool DTR_On = false;
    public float DTR_BlinkFreq = 0f;
    public Color DTR_Color = Color.green;

    [Header("MR")]
    public bool MR_On = false;
    public float MR_BlinkFreq = 0f;
    public Color MR_Color = Color.green;

    [Header("PWR")]
    public bool PWR_On = true;
    public float PWR_BlinkFreq = 0f;
    public Color PWR_Color = Color.green;

    // --- LED IDs for unified control & bitpacking ---
    public const int LED_RD = 0;
    public const int LED_TD = 1;
    public const int LED_CD = 2;
    public const int LED_OH = 3;
    public const int LED_AA = 4;
    public const int LED_HS = 5;
    public const int LED_DTR = 6;
    public const int LED_MR = 7;
    public const int LED_PWR = 8;

    private const int LED_COUNT = 9;

    private bool authorized = false;

    private MaterialPropertyBlock _mpb;
    [UdonSynced] private int _packedLedState0;
    [UdonSynced] private int _packedLedState1;
    [UdonSynced] private int _packedLedState2;

    [SerializeField, Tooltip("Player names for which this script will be active")]
    private string[] whitelistedUsers = new string[] { "VR Phone", "EurofurenceVR" };

    private bool IsUserWhitelisted(string displayName)
    {
        return System.Array.IndexOf(whitelistedUsers, displayName) != -1;
    }

    void Start()
    {
        // Make sure we apply initial inspector values at world load
        ApplyToMaterial();
        if (IsUserWhitelisted(Networking.LocalPlayer.displayName))
        {
            authorized = true;
        }
    }

    /// <summary>
    /// Checks if the local player is authorized upon joining the instance and starts the update loop if so.
    /// </summary>
    /// <param name="player"></param>
    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (authorized)
        {
            if (player.isLocal)
            {
                Networking.SetOwner(Networking.LocalPlayer, gameObject);
            }
            else
            {
                _u_RequestSync();
            }
        }
    }

    public void _u_SendSync()
    {
        if (authorized)
        {
            if (!Networking.IsOwner(Networking.LocalPlayer, gameObject))
            {
                Networking.SetOwner(Networking.LocalPlayer, gameObject);
            }
            RequestSerialization();
        }
    }
    private void _u_RequestSync()
    {
        SendCustomEventDelayedSeconds(nameof(_u_SendSync), 2.5f);
        SendCustomEventDelayedSeconds(nameof(_u_SendSync), 5f);
        SendCustomEventDelayedSeconds(nameof(_u_SendSync), 10f);
        SendCustomEventDelayedSeconds(nameof(_u_SendSync), 15f);
    }

    // --------------------------------------------------------------------
    // Full bitpack: 3 ints, 1 byte per LED:
    //
    // Per LED byte layout (bits inside that byte):
    // bit 0      : on/off
    // bits 1..4  : blink index (0..15 -> ~0..16 Hz)
    // bits 5..7  : reserved (currently 0)
    //
    // _packedLedState0: LEDs 0..3   (RD, TD, CD, OH)
    // _packedLedState1: LEDs 4..7   (AA, HS, DTR, MR)
    // _packedLedState2: LED  8      (PWR) in bits 0..7
    // --------------------------------------------------------------------

    public override void OnPreSerialization()
    {
        _packedLedState0 = 0;
        _packedLedState1 = 0;
        _packedLedState2 = 0;

        for (int i = 0; i < LED_COUNT; i++)
        {
            bool on;
            float blink;

            // read current state
            if (i == LED_RD)
            {
                on = RD_On; blink = RD_BlinkFreq;
            }
            else if (i == LED_TD)
            {
                on = TD_On; blink = TD_BlinkFreq;
            }
            else if (i == LED_CD)
            {
                on = CD_On; blink = CD_BlinkFreq;
            }
            else if (i == LED_OH)
            {
                on = OH_On; blink = OH_BlinkFreq;
            }
            else if (i == LED_AA)
            {
                on = AA_On; blink = AA_BlinkFreq;
            }
            else if (i == LED_HS)
            {
                on = HS_On; blink = HS_BlinkFreq;
            }
            else if (i == LED_DTR)
            {
                on = DTR_On; blink = DTR_BlinkFreq;
            }
            else if (i == LED_MR)
            {
                on = MR_On; blink = MR_BlinkFreq;
            }
            else // LED_PWR
            {
                on = PWR_On; blink = PWR_BlinkFreq;
            }

            int onBit = on ? 1 : 0;
            int blinkIdx = QuantizeBlink(blink) & 0xF; // 4 bits

            int packedByte = (onBit & 0x1)
                           | ((blinkIdx & 0xF) << 1);
            // bits 5..7 stay 0 (reserved)

            int wordIndex = i / 4;
            int byteIndexInWord = i % 4;
            int shift = byteIndexInWord * 8;

            if (wordIndex == 0)
            {
                _packedLedState0 |= (packedByte << shift);
            }
            else if (wordIndex == 1)
            {
                _packedLedState1 |= (packedByte << shift);
            }
            else
            {
                _packedLedState2 |= (packedByte << shift);
            }
        }
    }

    public override void OnDeserialization()
    {
        for (int i = 0; i < LED_COUNT; i++)
        {
            int wordIndex = i / 4;
            int byteIndexInWord = i % 4;
            int shift = byteIndexInWord * 8;

            int word = (wordIndex == 0) ? _packedLedState0
                     : (wordIndex == 1) ? _packedLedState1
                     : _packedLedState2;

            int packedByte = (word >> shift) & 0xFF;

            bool on = (packedByte & 0x1) != 0;
            int blinkIdx = (packedByte >> 1) & 0xF;
            // int reserved = (packedByte >> 5) & 0x7; // currently unused

            float blinkFreq = DequantizeBlink(blinkIdx);

            SetLED(i, on, blinkFreq);
        }
        ApplyToMaterial();
    }

    /// <summary>
    /// Receives the active player change event, checks if the player is the mqtt user, and updates the active player accordingly.
    /// </summary>
    [NetworkCallable(maxEventsPerSecond: 5)]
    public void ReceiveLedChange(int pack0, int pack1, int pack2)
    {
        if (!IsUserWhitelisted(NetworkCalling.CallingPlayer.displayName))
            return;
        _packedLedState0 = pack0;
        _packedLedState1 = pack1;
        _packedLedState2 = pack2;
        OnDeserialization(); // Use OnDeserialization that already handles bitpacks
    }
    private void SendLedChange()
    {
        if (!authorized)
            return;
    
        OnPreSerialization();
    
    #if UNITY_EDITOR && !COMPILER_UDONSHARP
        // In Unity Editor play mode, UdonNetworkCalling can't cast this proxy to IUdonEventReceiver.
        // Loop back locally so your visuals update during editor testing.
        OnDeserialization();
    #else
        NetworkCalling.SendCustomNetworkEvent(
            (IUdonEventReceiver)this,
            NetworkEventTarget.Others,
            nameof(ReceiveLedChange),
            _packedLedState0, _packedLedState1, _packedLedState2
        );
    #endif
    }

    private void ApplyToMaterial()
    {
        if (targetRenderer == null)
            return;

        if (_mpb == null)
            _mpb = new MaterialPropertyBlock();

        targetRenderer.GetPropertyBlock(_mpb, materialIndex);

        // Global settings
        _mpb.SetFloat("_LEDGlobalIntensity", ledGlobalIntensity);
        _mpb.SetFloat("_LEDSoftness", ledSoftness);

        // RD
        _mpb.SetFloat("_RD_On", RD_On ? 1f : 0f);
        _mpb.SetFloat("_RD_BlinkFreq", RD_BlinkFreq);
        _mpb.SetColor("_RD_Color", RD_Color);

        // TD
        _mpb.SetFloat("_TD_On", TD_On ? 1f : 0f);
        _mpb.SetFloat("_TD_BlinkFreq", TD_BlinkFreq);
        _mpb.SetColor("_TD_Color", TD_Color);

        // CD
        _mpb.SetFloat("_CD_On", CD_On ? 1f : 0f);
        _mpb.SetFloat("_CD_BlinkFreq", CD_BlinkFreq);
        _mpb.SetColor("_CD_Color", CD_Color);

        // OH
        _mpb.SetFloat("_OH_On", OH_On ? 1f : 0f);
        _mpb.SetFloat("_OH_BlinkFreq", OH_BlinkFreq);
        _mpb.SetColor("_OH_Color", OH_Color);

        // AA
        _mpb.SetFloat("_AA_On", AA_On ? 1f : 0f);
        _mpb.SetFloat("_AA_BlinkFreq", AA_BlinkFreq);
        _mpb.SetColor("_AA_Color", AA_Color);

        // HS
        _mpb.SetFloat("_HS_On", HS_On ? 1f : 0f);
        _mpb.SetFloat("_HS_BlinkFreq", HS_BlinkFreq);
        _mpb.SetColor("_HS_Color", HS_Color);

        // DTR
        _mpb.SetFloat("_DTR_On", DTR_On ? 1f : 0f);
        _mpb.SetFloat("_DTR_BlinkFreq", DTR_BlinkFreq);
        _mpb.SetColor("_DTR_Color", DTR_Color);

        // MR
        _mpb.SetFloat("_MR_On", MR_On ? 1f : 0f);
        _mpb.SetFloat("_MR_BlinkFreq", MR_BlinkFreq);
        _mpb.SetColor("_MR_Color", MR_Color);

        // PWR
        _mpb.SetFloat("_PWR_On", PWR_On ? 1f : 0f);
        _mpb.SetFloat("_PWR_BlinkFreq", PWR_BlinkFreq);
        _mpb.SetColor("_PWR_Color", PWR_Color);

        targetRenderer.SetPropertyBlock(_mpb, materialIndex);
    }

    // --------------------------------------------------------------------
    // LED control method
    //
    // ledId: use LED_RD .. LED_PWR
    // on   : LED on/off
    // blinkFreq: LED blink frequency (Hz)
    // --------------------------------------------------------------------
    private void SetLED(int ledId, bool on, float blinkFreq)
    {
        switch (ledId)
        {
            case LED_RD:
                RD_On = on;
                RD_BlinkFreq = blinkFreq;
                break;

            case LED_TD:
                TD_On = on;
                TD_BlinkFreq = blinkFreq;
                break;

            case LED_CD:
                CD_On = on;
                CD_BlinkFreq = blinkFreq;
                break;

            case LED_OH:
                OH_On = on;
                OH_BlinkFreq = blinkFreq;
                break;

            case LED_AA:
                AA_On = on;
                AA_BlinkFreq = blinkFreq;
                break;

            case LED_HS:
                HS_On = on;
                HS_BlinkFreq = blinkFreq;
                break;

            case LED_DTR:
                DTR_On = on;
                DTR_BlinkFreq = blinkFreq;
                break;

            case LED_MR:
                MR_On = on;
                MR_BlinkFreq = blinkFreq;
                break;

            case LED_PWR:
                PWR_On = on;
                PWR_BlinkFreq = blinkFreq;
                break;

            default:
                // invalid id, do nothing
                return;
        }
    }

    public void _u_SetCarrierDetected(bool carrierDetect)
    {
        SetLED(LED_CD, carrierDetect, 0f);
        ApplyToMaterial();
        SendLedChange();
    }
    public void _u_SetActivity(bool reading, bool transmitting)
    {
        SetLED(LED_RD, reading, 15f);
        SetLED(LED_TD, transmitting, 16f);
        ApplyToMaterial();
        SendLedChange();
    }
    public void _u_SetReady(bool ready)
    {
        SetLED(LED_PWR, ready, 0f);
        SetLED(LED_DTR, ready, 0f);
        SetLED(LED_MR, ready, 0f);
        SetLED(LED_OH, ready, 0f);
        ApplyToMaterial();
        SendLedChange();
    }

    public void _u_SetOnline(bool online)
    {
        SetLED(LED_RD, online, 15f);
        SetLED(LED_TD, online, 16f);
        SetLED(LED_CD, online, 0f);
        SetLED(LED_HS, online, 0f);
        ApplyToMaterial();
        SendLedChange();
        if (online)
        {
            _audioSource.Play();
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(PlayerSound));
        }
    }

    public void PlayerSound()
    {
        _audioSource.Play();
    }
    // --------------------------------------------------------------------
    // Quantization helpers
    // --------------------------------------------------------------------

    // 4-bit blink index -> 0..15 mapped to 0..~16 Hz
    private int QuantizeBlink(float blinkFreq)
    {
        if (blinkFreq <= 0f) return 0;

        // clamp 0..16 Hz
        if (blinkFreq > 16f) blinkFreq = 16f;

        // map 0..16 -> 0..15
        float norm = blinkFreq / 16f;
        int idx = Mathf.RoundToInt(norm * 15f);

        if (idx < 0) idx = 0;
        if (idx > 15) idx = 15;

        return idx;
    }

    private float DequantizeBlink(int idx)
    {
        if (idx < 0) idx = 0;
        if (idx > 15) idx = 15;

        if (idx == 0) return 0f;
        return (idx / 15f) * 16f;
    }
}
