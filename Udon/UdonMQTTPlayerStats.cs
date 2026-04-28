using UdonSharp;
using UnityEngine;
using VRC.SDK3.Data;
using VRC.SDKBase;

[
    UdonBehaviourSyncMode(BehaviourSyncMode.None),
    DefaultExecutionOrder(9999), // Ensure this runs after the MQTT Manager
]
public class UdonMQTTPlayerStats : UdonSharpBehaviour
{
    [SerializeField, Tooltip("MQTT Manager")]
    private UdonMQTTManager mqttManager;
    [SerializeField, Tooltip("The MQTT topic to publish to (e.g. udonmqtt/playerstats")]
    private string mqttTopic = "udonmqtt/playerstats";
    [SerializeField, Tooltip("Sets the update loop interval")]
    private float statsUpdateInterval = 5f;
    private bool _isUpdateLoopRunning = false;
    private bool _terminateUpdateLoop = false;
    [SerializeField, Tooltip("Activate debug logging")]
    private bool debugMode = false; // Set to true to enable debug logs
    [SerializeField, Tooltip("Player names for which this script will be active")]
    private string[] whitelistedUsers = new string[] { "VR Phone", "EurofurenceVR" };
    private bool IsUserWhitelisted(string displayName)
    {
        return System.Array.IndexOf(whitelistedUsers, displayName) != -1;
    }
    private bool authorized = false;


    /// <summary>
    /// Sets the authorized flag to true if the local player's display name matches the mqttUser.
    /// </summary>
    private void Start()
    {
        if (IsUserWhitelisted(Networking.LocalPlayer.displayName))
        {
            authorized = true;
            _u_StartUpdateLoop();
        }
        else
        {
            this.gameObject.SetActive(false); // Disable the object if not authorized
            Destroy(this.gameObject);
        }
    }
    /// <summary>
    /// Sends player statistics to the MQTT topic if the player is authorized.
    /// </summary>
    private void SendPlayerStats()
    {
        if (authorized)
        {
            int playerCount = VRCPlayerApi.GetPlayerCount();
            var players = new VRCPlayerApi[playerCount];
            VRCPlayerApi.GetPlayers(players);

            // Data list to hold player data tokens
            DataList playerDataTokens = new DataList();

            for (int i = 0; i < playerCount; i++)
            {
                // Collect player position
                DataDictionary playerPosition = new DataDictionary();
                { playerPosition["x"] = players[i].GetPosition().x; }
                { playerPosition["y"] = players[i].GetPosition().y; }
                { playerPosition["z"] = players[i].GetPosition().z; }

                // Collect player data
                DataDictionary playerData = new DataDictionary();
                { playerData["name"] = mqttManager._u_MD5Hash(players[i].displayName); }
                { playerData["isLocal"] = players[i].isLocal; }
                { playerData["isMaster"] = players[i].isMaster; }
                { playerData["isInstanceOwner"] = players[i].isInstanceOwner; }
                { playerData["isUserInVR"] = players[i].IsUserInVR(); }
                { playerData["position"] = playerPosition; }

                playerDataTokens.Add(new DataToken(playerData));
            }

            // Build the player list dictionary
            DataDictionary playerList = new DataDictionary();
            { playerList["timestamp"] = System.DateTimeOffset.UtcNow.ToUnixTimeSeconds(); }
            { playerList["playerCount"] = playerCount; }
            { playerList["players"] = playerDataTokens; }
            
            if (VRCJson.TrySerializeToJson(playerList, JsonExportType.Minify, out DataToken result))
            {
                mqttManager._u_MQTTPublish(mqttTopic, result.String, true);
            }
        }
    }
    /// <summary>
    /// Starts the update loop if it is not already running, and resets the termination flag if it was set.
    /// </summary>
    private void _u_StartUpdateLoop()
    {
        if (!_isUpdateLoopRunning)
        {
            _isUpdateLoopRunning = true;
            SendCustomEventDelayedFrames(nameof(_u_UpdateLoop), 1);
            if (debugMode) Debug.Log("Started update loop");
        }
        if (_terminateUpdateLoop)
        {
            _terminateUpdateLoop = false;
        }
    }
    /// <summary>
    /// Stops the update loop next time it is running (since we can't cancel delayed events)
    /// </summary>
    private void _u_StopUpdateLoop()
    {
        _terminateUpdateLoop = true;
    }
    /// <summary>
    /// Is called each frame after StartUpdateLoop() was called, runs until StopUpdateLoop() is called
    /// </summary>
    public void _u_UpdateLoop()
    {
        if (_terminateUpdateLoop)
        {
            if (debugMode) Debug.Log("Stopping update loop");
            _isUpdateLoopRunning = false;
        }
        else
        {
            SendPlayerStats();
            SendCustomEventDelayedSeconds(nameof(_u_UpdateLoop), statsUpdateInterval);
        }
    }
}
