using System;
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Data;
#if UNITY_EDITOR && !COMPILER_UDONSHARP
using System.Reflection;
#endif

[
    UdonBehaviourSyncMode(BehaviourSyncMode.None),
    DefaultExecutionOrder(-9000), // Ensure this runs before the MQTT Object scripts
]
public class UdonMQTTManager : UdonSharpBehaviour
{
    const int MAX_ACTIVE_CONNECTIONS = 256;
    const int MAX_USABLE_CONNECTIONS = 255;
    const float PING_INTERVAL_SECONDS = 10f;
#if UNITY_EDITOR
    const int PONG_TIMEOUT_FRAMES = 6000; // editor can hitch; ~10s at 60fps
#else
    const int PONG_TIMEOUT_FRAMES = 100;
#endif
    const string DATA_PREFIX = "[UdonMQTT]";
    const string LOG_PREFIX = "[UdonMQTTInfo]";
    private const string BASE64_CHARACTERS = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="; // Valid Base64 Characters

    // Connections management
    UdonSharpBehaviour[] connectionRequesters;
    string connectionKey = "";
    bool[] connectionIsMQTT;

    // Status information
    private bool online = false;
    public bool Online { get { return online; } }
    private bool _lastOnline = false;
    private bool connectionLost = false;
    private string managerTopic; // The topic this manager listens to for helper messages, derived from managerTopicPrefix and managerWorldId

    // Update loop
    float secondsSinceLastPing = 0;
    bool awaitingPong;
    int framesSinceAwaitingPong;

    [SerializeField, Tooltip("Which topic prefix should the manager use for status messages?")]
    private string managerTopicPrefix = "udonmqtt/manager";
    [SerializeField, Tooltip("Unique name for this helper deployment (e.g. 'eurofurence2026'). Must match the helper app config and not use special characters or spaces. Used as session discriminator in discovery messages.")]
    public string managerWorldId = "ef2026";
    private bool authorized = false; // Used to check if the user is authorized to use the MQTT manager
    private bool keyExchangeDone = false; // Used to check if the first key exchange has been done
    [SerializeField, Tooltip("Activate debug logging")]
    private bool debugMode = false; // Set to true to enable debug logs
    [SerializeField, Tooltip("Player names for which this script will be active")]
    private string[] whitelistedUsers = new string[] { "VR Phone", "EurofurenceVR" };
    [SerializeField, Tooltip("Status display (Optional)")]
    ModemLedController statusDisplay;

    private bool statusDisplayAttached = false;

    // <summary>
    // Returns true if the given display name is in the whitelisted users list.
    // </summary>
    private bool IsUserWhitelisted(string displayName)
    {
        return System.Array.IndexOf(whitelistedUsers, displayName) != -1;
    }
    private string keyboardInput = ""; // Used to store keyboard input characters

#if UNITY_EDITOR
    // Editor injection bridge (works via UdonBehaviour SetProgramVariable + SendCustomEvent)
    [NonSerialized] public string _editorInjectedJson;

    [NonSerialized] public bool  editorOnline;
    [NonSerialized] public bool  editorAuthorized;
    [NonSerialized] public bool  editorKeyExchangeDone;
    [NonSerialized] public bool  editorConnectionLost;
    [NonSerialized] public bool  editorAwaitingPong;
    [NonSerialized] public float editorSecondsSinceLastPing;
    [NonSerialized] public int   editorFramesSinceAwaitingPong;

    // <summary>
    // Copies internal runtime state into public editor-visible fields so the custom inspector can read them.
    // </summary>
    public void _u_EditorRefreshState()
    {
        editorOnline                 = online;
        editorAuthorized             = authorized;
        editorKeyExchangeDone        = keyExchangeDone;
        editorConnectionLost         = connectionLost;
        editorAwaitingPong           = awaitingPong;
        editorSecondsSinceLastPing   = secondsSinceLastPing;
        editorFramesSinceAwaitingPong = framesSinceAwaitingPong;
    }

    // <summary>
    // Processes a JSON string injected from the editor via SetProgramVariable, then clears it.
    // Allows the custom inspector to simulate incoming helper messages without a real connection.
    // </summary>
    public void _u_EditorConsumeInjectedJson()
    {
        if (!string.IsNullOrEmpty(_editorInjectedJson))
        {
            _u_ProcessDecodedJson(_editorInjectedJson);
            _editorInjectedJson = "";
        }
    }

#endif
    // <summary>
    // Called when the script is loaded.
    // This is used to initialize the connection data arrays and reset the state of the helper.
    // </summary>
    void Start()
    {
        connectionRequesters = new UdonSharpBehaviour[MAX_ACTIVE_CONNECTIONS];
        connectionIsMQTT = new bool[MAX_ACTIVE_CONNECTIONS];
    
        if (IsUserWhitelisted(Networking.LocalPlayer.displayName))
        {
            authorized = true;
            Debug.Log(DATA_PREFIX + " RESET");
            managerTopic = managerTopicPrefix + "/"  + _u_MD5Hash(Networking.LocalPlayer.displayName);
        }
    
        if (statusDisplay != null)
            statusDisplayAttached = true;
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
    // Starts the owner check loop if the user is authorized.
    // Otherwise, it disables the object.
    // </summary>
    public override void OnPlayerJoined(VRCPlayerApi player)
    {
        if (player.isLocal)
            if (authorized)
            {
                Networking.SetOwner(Networking.LocalPlayer, this.gameObject); // Set ownership to the local player if authorized
                if (statusDisplayAttached) 
                {
                    statusDisplay._u_SetReady(true);
                }
            }
            else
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
            if (authorized)
            {
                _u_MQTTPublish(managerTopic , "{\"status\":\"offline\",\"activePlayer\":\"" + Networking.LocalPlayer.displayName + "\",\"managerWorldId\":\"" + managerWorldId + "\",\"time\":\"" + System.DateTime.Now.ToString("HH:mm:ss") + "\"}", false);
                if (statusDisplayAttached)
                {
                    statusDisplay._u_SetOnline(false);
                    statusDisplay._u_SetReady(false);
                }
            }
        }

    }
    // <summary>
    // Processes decoded JSON strings received from the helper program.
    // </summary>
    private void _u_ProcessDecodedJson(string decodedString)
    {
        if (authorized)
        {
            if (VRCJson.TryDeserializeFromJson(decodedString, out DataToken result))
            {
                if (result.TokenType == TokenType.DataDictionary)
                {
                    DataDictionary _dictionary = result.DataDictionary;
        
                    if (_dictionary.ContainsKey("T"))
                    {
                        string type = _dictionary["T"].String;
        
                        if (type == "k")
                        {
                            if (_dictionary.ContainsKey("d"))
                            {
                                string newConnectionKey = _dictionary["d"].String;
                                if (connectionKey != newConnectionKey)
                                {
                                    connectionKey = newConnectionKey;
                                    keyExchangeDone = true;
                                    if (debugMode) Debug.Log(LOG_PREFIX + " New key received: " + connectionKey);
                                }
        
                                if (online == false)
                                {
                                    online = true;
                                    Debug.Log(DATA_PREFIX + " ONLINE");
                                    // Status JSON so the helper app always sees the current session.
                                    // managerID ties discovery messages to this specific VRChat world.
                                    DataDictionary status = new DataDictionary();
                                    status["status"] = "online";
                                    status["activePlayer"] = Networking.LocalPlayer.displayName;
                                    status["managerID"] = managerWorldId;
                                    status["time"] = System.DateTime.Now.ToString("HH:mm:ss");

                                    if (VRCJson.TrySerializeToJson(status, JsonExportType.Minify, out DataToken statusResult))
                                    {
                                        _u_MQTTPublish(managerTopicPrefix + "/" + managerWorldId + "/" + _u_MD5Hash(Networking.LocalPlayer.displayName) , statusResult.String, false);
                                    }
                                    
                                    if (statusDisplayAttached) statusDisplay._u_SetOnline(true);
        
                                    if (debugMode) Debug.Log(LOG_PREFIX + " Pong received. We are now online.");
        
                                    if (connectionLost)
                                    {
                                        if (debugMode) Debug.Log(LOG_PREFIX + " Recovering from lost connection.");
                                        connectionLost = false;
                                        for (int i = 0; i < MAX_USABLE_CONNECTIONS; i++)
                                        {
                                            if (connectionRequesters[i] != null)
                                                connectionRequesters[i].SendCustomEventDelayedSeconds("_u_HelperReconnected", 1f);
                                        }
                                    }
                                }
        
                                awaitingPong = false;
                                framesSinceAwaitingPong = 0;
                            }
                        }
                        else if (type == "u")
                        {
                            if (_dictionary.ContainsKey("i"))
                            {
                                int connectionID = (int)_dictionary["i"].Number;
                                if (connectionRequesters[connectionID] != null)
                                    connectionRequesters[connectionID].SendCustomEvent("_u_MQTTUnsubscribedTopic");
                            }
                        }
                        else if (type == "s")
                        {
                            if (_dictionary.ContainsKey("i") && _dictionary.ContainsKey("d"))
                            {
                                int connectionID = (int)_dictionary["i"].Number;
                                if (connectionRequesters[connectionID] != null)
                                    connectionRequesters[connectionID].SendCustomEvent("_u_MQTTSubscribedTopic");
                            }
                        }
                        else if (type == "r")
                        {
                            if (_dictionary.ContainsKey("i") && _dictionary.ContainsKey("d"))
                            {
                                int connectionID = (int)_dictionary["i"].Number;
                                if (connectionRequesters[connectionID] != null)
                                    connectionRequesters[connectionID].SendCustomEvent("_u_MQTTResubscribedTopic");
                            }
                        }
                        else if (type == "m")
                        {
                            if (_dictionary.ContainsKey("i") && _dictionary.ContainsKey("d"))
                            {
                                int connectionID = (int)_dictionary["i"].Number;
                                string mqttData = _dictionary["d"].String;
                                if (connectionRequesters[connectionID] != null)
                                {
                                    connectionRequesters[connectionID].SetProgramVariable("mqttData", mqttData);
                                    connectionRequesters[connectionID].SendCustomEvent("_u_MQTTDataReceived");
                                }
                            }
                        }
                    }
                    else if (debugMode) Debug.LogError(LOG_PREFIX + " Invalid JSON data received: " + decodedString);
                }
            }
        }
    }


    // <summary>
    // Handles ping/pong keepalive, detects connection loss, and reads base64-encoded JSON
    // arriving character-by-character via the keyboard input stream from the helper program.
    // </summary>
    void Update()
    {
        if (authorized) {
            secondsSinceLastPing += Time.deltaTime;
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
                // Measure time since ping response in number of frames, as the response should be 
                // nearly instantaneous.  VRChat may lag and drop connection for a while, but the
                // helper program never should.  If VRChat is running successfully and pong isn't
                // received, its safe to assume the connection is dead.
                if (++framesSinceAwaitingPong > PONG_TIMEOUT_FRAMES && online)
                {
                    Debug.LogError(LOG_PREFIX + " Pong timeout. We are now offline.");
                    online = false;

                    connectionLost = true;
                    if (statusDisplayAttached)
                    {
                        statusDisplay._u_SetOnline(false);
                    }
                }
            }
            
            foreach (char c in Input.inputString)
            {
                if ((c == '\n')) // enter/return
                {
                    if (keyboardInput.Length != 0)
                    {
                        if (debugMode) Debug.Log("Keyboard Debug (coded): " + keyboardInput);
                        string decodedString = _u_DecodeBase64(_u_FilterBase64(keyboardInput));
                        if (debugMode) Debug.Log("Keyboard Debug (decoded): " + decodedString);
                        _u_ProcessDecodedJson(decodedString);
                        keyboardInput = "";
                    }
                }
                else
                {
                    keyboardInput += c;
                }
            }
        }
    }

    // <summary>
    // Publish data to a topic.
    // Retain is a boolean that determines if the data should be retained by the broker.
    // Example log: [UdonMQTT] 123456789 PUBR dGVzdC90b3BpYw== dGVzdC9kYXRh
    // Example log: [UdonMQTT] 123456789 PUB dGVzdC90b3BpYw== dGVzdC9kYXRh
    // </summary>
    public bool _u_MQTTPublish(string topic, string data, bool retain)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                string pubType = retain ? " PUBR" : " PUB";
                byte[] utf16TopicBytes = _u_EncodingUnicodeGetBytes(topic);
                byte[] utf16DataBytes = _u_EncodingUnicodeGetBytes(data);
                Debug.Log(DATA_PREFIX + " " + connectionKey + pubType + " " + Convert.ToBase64String(utf16TopicBytes) + " " + Convert.ToBase64String(utf16DataBytes));
                result = true;
            }
        }
        return result;
    }
    // <summary>
    // Resubscribe connectionID to a different topic.
    // Example log: [UdonMQTT] 123456789 RESUB 0 dGVzdC90b3BpYw==
    // </summary>
    public bool _u_MQTTResubscribe(int connectionID, string topic)
    {
        bool result = false;
        if (authorized) 
        {
            if (online && keyExchangeDone)
            {
                if (connectionIsMQTT[connectionID] && connectionID >= 0)
                {
                    byte[] utf16Bytes = _u_EncodingUnicodeGetBytes(topic);
                    Debug.Log(DATA_PREFIX + " " + connectionKey + " RESUB" + " " + connectionID + " " + Convert.ToBase64String(utf16Bytes));
                    result = true;
                }
                else Debug.LogError(LOG_PREFIX + " Resubscribe error, connectionID: Argument out of range");
            }
        }
        return result;
    }
    // <summary>
    // Subscribe connectionID to a topic.
    // Example log: [UdonMQTT] 123456789 SUB 0 dGVzdC90b3BpYw==
    // </summary>
    public bool _u_MQTTSubscribe(int connectionID, string topic, UdonSharpBehaviour mqttObject)
    {
        bool result = false;
        if (authorized) 
        {
            if (online && keyExchangeDone)
            {
                if (connectionRequesters[connectionID] == null && connectionID >= 0)
                {
                    connectionRequesters[connectionID] = mqttObject;
                    connectionIsMQTT[connectionID] = true;
                    byte[] utf16Bytes = _u_EncodingUnicodeGetBytes(topic);
                    Debug.Log(DATA_PREFIX + " " + connectionKey + " SUB" + " " + connectionID + " " + Convert.ToBase64String(utf16Bytes));
                    result = true;
                }
            }
        }
        return result;
    }
    // <summary>
    // Unsubscribe connectionID from its topic.
    // Example log: [UdonMQTT] 123456789 UNSUB 0
    // </summary>
    public bool _u_MQTTUnsubscribe(int connectionID, string topic)
    {
        bool result = false;
        if (authorized)
        {
            if (online && keyExchangeDone)
            {
                if (connectionID < 0 || connectionID >= MAX_USABLE_CONNECTIONS)
                {
                    Debug.LogError(LOG_PREFIX + " Unsubscribe error, connectionID: Argument out of range");
                }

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
        }
        return result;
    }

    // <summary>
    // Encodes a string to a UTF-16 LE byte array (2 bytes per character, little-endian).
    // Used to base64-encode topics and payloads before writing them to the log.
    // </summary>
    byte[] _u_EncodingUnicodeGetBytes(string s)
    {
        byte[] data = new byte[s.Length * 2];
        int offset = 0;
        for (int i = 0; i < s.Length; i++)
        {
            ushort charUTF16 = Convert.ToUInt16(s[i]);
            data[offset++] = (byte)(charUTF16 & 0xFF);
            data[offset++] = (byte)((charUTF16 & 0xFF00) >> 8);
        }
        return data;
    }
    // <summary>
    // Strips any characters from the input that are not valid Base64, preventing decode errors
    // caused by stray keypresses or terminal control characters mixed into the keyboard stream.
    // </summary>
    private string _u_FilterBase64(string input)
    {
        string filtered = "";
        foreach (char c in input)
        {
            if (BASE64_CHARACTERS.IndexOf(c) != -1) // Only allow Base64 characters
            {
                filtered += c;
            }
        }
        return filtered;
    }
    // <summary>
    // Decodes a Base64 string to a plain UTF-8 string.
    // Operates on the binary level to avoid relying on System.Convert, which is unavailable in Udon.
    // </summary>
    public string _u_DecodeBase64(string input)
    {
        string binaryString = "";
        string decodedString = "";

        // Remove padding '=' characters
        input = input.TrimEnd('=');

        // Convert each Base64 character to its 6-bit binary equivalent
        for (int i = 0; i < input.Length; i++)
        {
            int index = BASE64_CHARACTERS.IndexOf(input[i]);
            if (index >= 0)
            {
                binaryString += _u_ConvertToBinary(index, 6);
            }
        }

        // Convert binary string to ASCII characters (8-bit per char)
        for (int i = 0; i < binaryString.Length; i += 8)
        {
            if (i + 8 > binaryString.Length)
                break;

            string byteString = binaryString.Substring(i, 8);
            char decodedChar = (char)_u_ConvertToInt(byteString);
            decodedString += decodedChar;
        }

        return decodedString;
    }
    // <summary>
    // Converts an integer to a binary string of exactly bitLength digits, zero-padded on the left.
    // Used by _u_DecodeBase64 to expand each Base64 character into its 6-bit representation.
    // </summary>
    private string _u_ConvertToBinary(int value, int bitLength)
    {
        string binary = "";
        for (int i = 0; i < bitLength; i++)
        {
            binary = ((value % 2 == 1) ? "1" : "0") + binary;
            value /= 2;
        }
        return binary;
    }

    // <summary>
    // Converts a binary string (e.g. "01001000") to its integer value.
    // Used by _u_DecodeBase64 to turn 8-bit groups back into characters.
    // </summary>
    private int _u_ConvertToInt(string binary)
    {
        int value = 0;
        for (int i = 0; i < binary.Length; i++)
        {
            value = (value << 1) + (binary[i] == '1' ? 1 : 0);
        }
        return value;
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