#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEngine;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;

[InitializeOnLoad]
public static class UdonMQTTEditorDriver
{

    private const string UDON_TAG   = "[UdonMQTT]";
    private const string LOG_PREFIX = "[UdonMQTTInfo]";

    private const string PREF_HOST            = "UdonMQTT.Editor.Host";
    private const string PREF_PORT            = "UdonMQTT.Editor.Port";
    private const string PREF_TLS             = "UdonMQTT.Editor.Tls";
    private const string PREF_USER            = "UdonMQTT.Editor.Username";
    private const string PREF_PASS            = "UdonMQTT.Editor.Password";
    private const string PREF_ALLOW_UNTRUSTED = "UdonMQTT.Editor.AllowUntrusted";

    // ── Per-project settings storage ──────────────────────────────────────────
    // Settings live in EditorUserSettings (UserSettings/, per project, per user),
    // not in global EditorPrefs, which are shared across ALL Unity projects - a
    // broker change in one project would silently change every other project's
    // driver. Legacy EditorPrefs values migrate on first access; the global keys
    // are left untouched for projects that still read them.
    private static string GetPrefString(string key, string fallback)
    {
        var v = EditorUserSettings.GetConfigValue(key);
        if (v != null) return v;
        var migrated = EditorPrefs.HasKey(key) ? EditorPrefs.GetString(key, fallback) : fallback;
        EditorUserSettings.SetConfigValue(key, migrated);
        return migrated;
    }

    private static void SetPrefString(string key, string value) =>
        EditorUserSettings.SetConfigValue(key, value ?? "");

    private static int GetPrefInt(string key, int fallback)
    {
        var v = EditorUserSettings.GetConfigValue(key);
        if (v != null && int.TryParse(v, out var parsed)) return parsed;
        var migrated = EditorPrefs.HasKey(key) ? EditorPrefs.GetInt(key, fallback) : fallback;
        EditorUserSettings.SetConfigValue(key, migrated.ToString());
        return migrated;
    }

    private static void SetPrefInt(string key, int value) =>
        EditorUserSettings.SetConfigValue(key, value.ToString());

    private static bool GetPrefBool(string key, bool fallback)
    {
        var v = EditorUserSettings.GetConfigValue(key);
        if (v != null && bool.TryParse(v, out var parsed)) return parsed;
        var migrated = EditorPrefs.HasKey(key) ? EditorPrefs.GetBool(key, fallback) : fallback;
        EditorUserSettings.SetConfigValue(key, migrated.ToString());
        return migrated;
    }

    private static void SetPrefBool(string key, bool value) =>
        EditorUserSettings.SetConfigValue(key, value.ToString());

    private static IMqttClient _client;
    private static int         _clientGeneration; // incremented each time a new client is created
    private static bool        _connecting;
    private static bool        _suppressReconnect;
    private static readonly object _lock = new object();

    // ── Connection state ──────────────────────────────────────────────────────
    internal enum ConnectionState { Disconnected, Connecting, Connected, Reconnecting }
    internal static ConnectionState State { get; private set; } = ConnectionState.Disconnected;

    private static int    _reconnectAttempt;
    private static double _reconnectAt = -1;
    private const double  ReconnectBaseDelay = 2.0;   // seconds
    private const double  ReconnectMaxDelay  = 60.0;  // seconds cap

    // ── Topic tracking ─────────────────────────────────────────────────────────
    private static readonly Dictionary<string, HashSet<int>> _idsByTopic =
        new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
    private static readonly Dictionary<int, string> _topicById =
        new Dictionary<int, string>();

    private static string _connectionKey;
    private static bool   _inOnUnityLog;
    private static bool   _pingPending;
    private static int    _pingRetryFrames;
    private static double _lastPingRespondedTime;
    private const double  PING_MIN_INTERVAL_SECONDS = 0.25;

    // ── Flap test ──────────────────────────────────────────────────────────────
    private static bool   _flapActive;
    private static int    _flapDropsLeft;
    internal static float FlapConnectedDuration = 5f; // editable from window
    private static double _flapNextDropTime     = double.MaxValue;
    private static ConnectionState _lastTickState = ConnectionState.Disconnected;

    // ── Message blackhole ──────────────────────────────────────────────────────
    internal static bool _blackholeActive;
    internal static int  _blackholeDropCount;

    // ── Ping timeout simulation ────────────────────────────────────────────────
    // When active, the editor ignores Udon PING messages so Udon never receives
    // the connection key, simulating an unresponsive bridge / PINGRESP timeout.
    internal static bool  _suppressPing;
    private  static double _suppressPingUntil = -1; // <0 means indefinite
    private  static int    _suppressPingCount;       // PINGs received while suppressed
    internal static float  PingSuppressionDuration = 10f;

    // ── Boot ──────────────────────────────────────────────────────────────────
    static UdonMQTTEditorDriver()
    {
        EditorApplication.playModeStateChanged += OnPlayModeChanged;
        Application.logMessageReceived         += OnUnityLog;
        EditorApplication.update               += Tick;
        EditorApplication.delayCall            += LoadPrefs;
    }

    private static void LoadPrefs()
    {
        // Touch every key once so legacy global-EditorPrefs values migrate into
        // this project's EditorUserSettings at editor boot.
        GetPrefString(PREF_HOST, "127.0.0.1");
        GetPrefInt(PREF_PORT, 1883);
        GetPrefBool(PREF_TLS, false);
        GetPrefBool(PREF_ALLOW_UNTRUSTED, true);
        GetPrefString(PREF_USER, "");
        GetPrefString(PREF_PASS, "");
    }

    // ── Play-mode lifecycle ────────────────────────────────────────────────────
    private static void OnPlayModeChanged(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredPlayMode)
        {
            _suppressReconnect = false;
            _reconnectAttempt  = 0;
            _reconnectAt       = -1;
            ResetSession();
            Connect();
        }
        else if (change == PlayModeStateChange.ExitingPlayMode)
        {
            DisconnectInternal(suppressFutureReconnects: true);
            ResetSession();
        }
    }


    private static void ResetSession()
    {
        lock (_lock)
        {
            _idsByTopic.Clear();
            _topicById.Clear();
            _connectionKey = MakeKey();
        }
        _pingPending          = false;
        _pingRetryFrames      = 0;
        _lastPingRespondedTime = 0;
    }

    private static string MakeKey()
    {
        const string chars = "abcdefghijklmnopqrstuvwxyz0123456789";
        var rnd = new System.Random(Guid.NewGuid().GetHashCode());
        var sb  = new StringBuilder(16);
        for (int i = 0; i < 16; i++) sb.Append(chars[rnd.Next(chars.Length)]);
        return sb.ToString();
    }

    // ── Editor tick ───────────────────────────────────────────────────────────
    private static void Tick()
    {
        if (!EditorApplication.isPlaying) return;

        // Pending PING response
        if (_pingPending)
        {
            if (_pingRetryFrames-- <= 0)
            {
                _pingPending = false;
                Debug.LogWarning($"{LOG_PREFIX} PING response gave up (manager not found / inject failed).");
            }
            else
            {
                var now = EditorApplication.timeSinceStartup;
                if (now - _lastPingRespondedTime >= PING_MIN_INTERVAL_SECONDS)
                {
                    if (SendKeyToWorld())
                    {
                        _lastPingRespondedTime = now;
                        _pingPending = false;
                    }
                }
            }
        }

        // Auto-reconnect countdown (ConnectCore keeps the backoff counter intact)
        if (State == ConnectionState.Reconnecting && _reconnectAt >= 0
            && EditorApplication.timeSinceStartup >= _reconnectAt)
        {
            _reconnectAt = -1;
            ConnectCore();
        }

        // Flap test
        var tickState = State;
        if (_flapActive)
        {
            // Detect transition into Connected — arm the next drop timer
            if (tickState == ConnectionState.Connected && _lastTickState != ConnectionState.Connected)
                _flapNextDropTime = EditorApplication.timeSinceStartup + FlapConnectedDuration;

            if (tickState == ConnectionState.Connected
                && EditorApplication.timeSinceStartup >= _flapNextDropTime)
            {
                _flapNextDropTime = double.MaxValue; // prevent re-trigger while disconnecting
                if (_flapDropsLeft > 0)
                {
                    _flapDropsLeft--;
                    Debug.Log($"{LOG_PREFIX} [Flap] Dropping connection ({_flapDropsLeft} drops remaining).");
                    ForceDisconnect();
                }
                else
                {
                    _flapActive = false;
                    Debug.Log($"{LOG_PREFIX} [Flap] Test complete — all drops done.");
                    UdonMQTTEditorSettingsWindow.RepaintIfOpen();
                }
            }
        }
        _lastTickState = tickState;

        // Auto-restore ping responses after timed suppression
        if (_suppressPing && _suppressPingUntil >= 0
            && EditorApplication.timeSinceStartup >= _suppressPingUntil)
        {
            _suppressPing      = false;
            _suppressPingUntil = -1;
            Debug.Log($"{LOG_PREFIX} [PingTimeout] Suppression lifted — PING responses restored ({_suppressPingCount} PING(s) were dropped).");
            UdonMQTTEditorSettingsWindow.RepaintIfOpen();
        }
    }

    // ── TB2 record framing (mirrors the bridge encoder; len = UTF-16 code units) ──
    internal static string FrameData(int connectionId, string payload) =>
        "m" + connectionId + "," + (payload ?? "").Length + ":" + payload + ";";

    internal static string FrameKey(string key) =>
        "k" + key.Length + ":" + key + ";";

    internal static string FrameAck(char tag, int connectionId) =>
        tag.ToString() + connectionId + ";";

    // ── Key / payload helpers ─────────────────────────────────────────────────
    private static bool SendKeyToWorld() =>
        SendRecordToWorld(FrameKey(_connectionKey));

    private static bool TopicFilterMatches(string filter, string topic)
    {
        if (filter == null || topic == null) return false;
        if (filter.Length == 0) return topic.Length == 0;

        if (filter.IndexOf('+') < 0 && filter.IndexOf('#') < 0)
            return string.Equals(filter, topic, StringComparison.Ordinal);

        var fParts = filter.Split('/');
        var tParts = topic.Split('/');

        int fi = 0, ti = 0;
        while (fi < fParts.Length && ti < tParts.Length)
        {
            var fp = fParts[fi];
            if (fp == "#") return fi == fParts.Length - 1;
            if (fp != "+" && !string.Equals(fp, tParts[ti], StringComparison.Ordinal))
                return false;
            fi++; ti++;
        }

        if (fi == fParts.Length) return ti == tParts.Length;
        if (fi == fParts.Length - 1 && fParts[fi] == "#") return true;
        return false;
    }

    private static string DecodeTextPayload(byte[] bytes)
    {
        if (bytes == null || bytes.Length == 0) return string.Empty;

        // Detect UTF-16 LE: majority of odd-index bytes are 0x00
        if ((bytes.Length & 1) == 0)
        {
            int zeros = 0;
            int pairs = Math.Min(bytes.Length / 2, 64);
            for (int i = 0; i < pairs; i++)
                if (bytes[i * 2 + 1] == 0x00) zeros++;

            if (zeros > pairs * 0.6f)
                return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
        }

        return Encoding.UTF8.GetString(bytes);
    }

    // Topics and payloads in the manager's log lines are escaped text (UdonMQTTManager._u_LogArg):
    // \\ backslash, \s space, \n \r \t, \xHH, \uHHHH, \e = empty. Returns null on a broken escape.
    private static string DecodeLogArg(string arg)
    {
        if (string.IsNullOrEmpty(arg)) return null;
        if (arg == "\\e") return "";
        if (arg.IndexOf('\\') < 0) return arg;
        var sb = new StringBuilder(arg.Length);
        for (int i = 0; i < arg.Length; i++)
        {
            char c = arg[i];
            if (c != '\\') { sb.Append(c); continue; }
            if (++i >= arg.Length) return null;
            switch (arg[i])
            {
                case '\\': sb.Append('\\'); break;
                case 's': sb.Append(' '); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'x':
                case 'u':
                {
                    int digits = arg[i] == 'x' ? 2 : 4;
                    if (i + digits >= arg.Length) return null;
                    if (!int.TryParse(arg.Substring(i + 1, digits), System.Globalization.NumberStyles.HexNumber,
                            System.Globalization.CultureInfo.InvariantCulture, out int v)) return null;
                    sb.Append((char)v);
                    i += digits;
                    break;
                }
                default: return null;
            }
        }
        return sb.ToString();
    }

    // ── Unity log → MQTT commands ─────────────────────────────────────────────
    private static void OnUnityLog(string condition, string stackTrace, LogType type)
    {
        if (_inOnUnityLog) return;
        if (!EditorApplication.isPlaying) return;
        if (string.IsNullOrEmpty(condition)) return;

        _inOnUnityLog = true;
        try
        {
            var idx = condition.IndexOf(UDON_TAG, StringComparison.Ordinal);
            if (idx < 0) return;

            var payload = condition.Substring(idx + UDON_TAG.Length).Trim();
            if (string.IsNullOrEmpty(payload)) return;

            var args = payload.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (args.Length == 0) return;

            // Status commands (no key required)
            if (args[0] == "PING")
            {
                if (_suppressPing)
                {
                    _suppressPingCount++;
                    Debug.Log($"{LOG_PREFIX} [PingTimeout] PING #{_suppressPingCount} suppressed — Udon will not receive key.");
                    return;
                }
                _pingPending     = true;
                _pingRetryFrames = 120;
                return;
            }

            if (args.Length < 2) return;

            var key = args[0];
            var cmd = args[1];

            if (!string.IsNullOrEmpty(_connectionKey) && key != _connectionKey) return;

            switch (cmd)
            {
                case "SUB":
                case "RESUB":
                    if (args.Length < 4) return;
                    if (!int.TryParse(args[2], out var subId)) return;
                    {
                        var topic = DecodeLogArg(args[3]);
                        if (topic == null) return;
                        Debug.Log($"{LOG_PREFIX} Subscribe request id={subId} topic={topic}.");
                        EditorApplication.delayCall += () =>
                        {
                            TrackSub(subId, topic);
                            if (_client != null && _client.IsConnected)
                            {
                                var filter = new MqttTopicFilterBuilder()
                                    .WithTopic(topic)
                                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
                                    .Build();
                                _client.SubscribeAsync(filter);
                            }
                            SendRecordToWorld(FrameAck(cmd == "SUB" ? 's' : 'r', subId));
                            Debug.Log($"{LOG_PREFIX} Subscribed id={subId} topic={topic}.");
                        };
                    }
                    return;

                case "UNSUB":
                    if (args.Length < 3) return;
                    if (!int.TryParse(args[2], out var unsubId)) return;
                    EditorApplication.delayCall += () =>
                    {
                        // Read topic before untracking; UntrackSub handles its own lock
                        string topic;
                        lock (_lock) _topicById.TryGetValue(unsubId, out topic);
                        UntrackSub(unsubId);

                        Debug.Log($"{LOG_PREFIX} Unsubscribing id={unsubId} topic={topic}.");
                        if (!string.IsNullOrEmpty(topic) && _client != null && _client.IsConnected)
                            _client.UnsubscribeAsync(topic);

                        SendRecordToWorld(FrameAck('u', unsubId));
                    };
                    return;

                case "PUB":
                case "PUBR":
                    if (args.Length < 4) return;
                    {
                        var topic  = DecodeLogArg(args[2]);
                        var data   = DecodeLogArg(args[3]);
                        if (topic == null || data == null) return;
                        var retain = cmd == "PUBR";
                        Debug.Log($"{LOG_PREFIX} Publish request topic={topic} retain={retain} data={data}");
                        EditorApplication.delayCall += () =>
                        {
                            if (_client != null && _client.IsConnected)
                            {
                                var msg = new MqttApplicationMessageBuilder()
                                    .WithTopic(topic)
                                    .WithPayload(Encoding.UTF8.GetBytes(data))
                                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
                                    .WithRetainFlag(retain)
                                    .Build();
                                _client.PublishAsync(msg);
                            }
                        };
                    }
                    return;
            }
        }
        finally
        {
            _inOnUnityLog = false;
        }
    }

    // ── MQTT connection ────────────────────────────────────────────────────────

    /// <summary>Manual connect entry (settings window, MCP): resets the reconnect
    /// backoff and supersedes any in-flight attempt so it always starts fresh with
    /// the currently saved settings — including mid-Play-Mode settings changes.</summary>
    internal static void Connect()
    {
        _suppressReconnect = false;
        _reconnectAttempt  = 0;
        _reconnectAt       = -1;

        if (_connecting)
        {
            // Supersede a hung in-flight attempt (e.g. wrong TLS/host): bumping the
            // generation makes its callbacks stale, so we can safely start over.
            ++_clientGeneration;
            var stale = _client;
            _client     = null;
            _connecting = false;
            if (stale != null) { try { stale.Dispose(); } catch { } }
        }

        ConnectCore();
    }

    private static void ConnectCore()
    {
        if (_connecting) return;

        if (_client != null)
        {
            if (_client.IsConnected) return;
            try { _client.Dispose(); } catch { }
            _client = null;
        }

        _connecting = true;
        State       = ConnectionState.Connecting;
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();

        var host           = GetPrefString(PREF_HOST, "127.0.0.1");
        var port           = GetPrefInt(PREF_PORT, 1883);
        var useTls         = GetPrefBool(PREF_TLS, false);
        var user           = GetPrefString(PREF_USER, "");
        var pass           = GetPrefString(PREF_PASS, "");
        var allowUntrusted = GetPrefBool(PREF_ALLOW_UNTRUSTED, true);

        try
        {
            var factory = new MqttFactory();
            _client = factory.CreateMqttClient();
            var gen = ++_clientGeneration; // capture generation for stale-event guard

            _client.ConnectedAsync += e =>
            {
                EditorApplication.delayCall += () =>
                {
                    if (gen != _clientGeneration) return; // stale
                    var wasReconnect = _reconnectAttempt > 0;
                    State             = ConnectionState.Connected;
                    _reconnectAttempt = 0;
                    _reconnectAt      = -1;
                    Debug.Log($"{LOG_PREFIX} Editor driver connected to {host}:{port} (TLS={useTls}).");
                    if (wasReconnect) ResubscribeAll();
                    UdonMQTTEditorSettingsWindow.RepaintIfOpen();
                };
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.DisconnectedAsync += e =>
            {
                EditorApplication.delayCall += () =>
                {
                    if (gen != _clientGeneration) return; // stale; a newer client is managing state
                    var wasConnected = State == ConnectionState.Connected;
                    State = ConnectionState.Disconnected;
                    Debug.LogWarning($"{LOG_PREFIX} Editor driver disconnected.");

                    if (wasConnected && EditorApplication.isPlaying && !_suppressReconnect)
                    {
                        State = ConnectionState.Reconnecting;
                        ScheduleReconnect();
                    }
                    UdonMQTTEditorSettingsWindow.RepaintIfOpen();
                };
                return System.Threading.Tasks.Task.CompletedTask;
            };

            _client.ApplicationMessageReceivedAsync += e =>
            {
                var topic = e.ApplicationMessage.Topic;
                // ToArray() copies just the segment (not the whole backing buffer)
                var payloadBytes = e.ApplicationMessage.PayloadSegment.ToArray();

                EditorApplication.delayCall += () =>
                {
                    if (_blackholeActive)
                    {
                        _blackholeDropCount++;
                        Debug.Log($"{LOG_PREFIX} [Blackhole] Dropped message on {topic} ({_blackholeDropCount} total).");
                        return;
                    }

                    var payload = DecodeTextPayload(payloadBytes);

                    // Mirror the bridge's size gate: the world rejects plen > 4096, and an
                    // oversized record would read as line corruption there, not as a drop.
                    if (payload.Length > 4096)
                    {
                        Debug.LogWarning($"{LOG_PREFIX} Dropping oversized message on {topic} ({payload.Length} UTF-16 units > 4096).");
                        return;
                    }

                    int[] ids;
                    lock (_lock)
                    {
                        if (_idsByTopic.Count == 0) return;
                        HashSet<int> union = null;
                        foreach (var kvp in _idsByTopic)
                        {
                            if (!TopicFilterMatches(kvp.Key, topic)) continue;
                            if (kvp.Value == null || kvp.Value.Count == 0) continue;
                            if (union == null) union = new HashSet<int>();
                            union.UnionWith(kvp.Value);
                        }
                        if (union == null || union.Count == 0) return;
                        ids = union.ToArray();
                    }

                    foreach (var id in ids)
                        SendRecordToWorld(FrameData(id, payload));
                };

                return System.Threading.Tasks.Task.CompletedTask;
            };

            var ob = new MqttClientOptionsBuilder()
                .WithClientId("UdonMQTT-UnityEditor-" + Guid.NewGuid().ToString("N").Substring(0, 8))
                .WithTcpServer(host, port)
                .WithCleanSession(true);

            if (!string.IsNullOrWhiteSpace(user))
                ob = ob.WithCredentials(user, pass ?? "");

            if (useTls)
                TryEnableTls(ob, allowUntrusted);

            _client.ConnectAsync(ob.Build()).ContinueWith(t =>
            {
                if (gen != _clientGeneration) return; // superseded by a newer attempt
                _connecting = false;
                if (t.IsFaulted)
                {
                    EditorApplication.delayCall += () =>
                    {
                        if (gen != _clientGeneration) return; // stale
                        State = ConnectionState.Disconnected;
                        Debug.LogError($"{LOG_PREFIX} Connect failed: {t.Exception?.GetBaseException()?.Message}");
                        if (EditorApplication.isPlaying && !_suppressReconnect)
                        {
                            State = ConnectionState.Reconnecting;
                            ScheduleReconnect();
                        }
                        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
                    };
                }
            });
        }
        catch (Exception ex)
        {
            _connecting = false;
            State       = ConnectionState.Disconnected;
            Debug.LogError($"{LOG_PREFIX} Connect exception: {ex}");
        }
    }

    private static void ScheduleReconnect()
    {
        _reconnectAttempt++;
        var delay = Math.Min(ReconnectBaseDelay * Math.Pow(2, _reconnectAttempt - 1), ReconnectMaxDelay);
        _reconnectAt = EditorApplication.timeSinceStartup + delay;
        Debug.Log($"{LOG_PREFIX} Reconnect attempt {_reconnectAttempt} scheduled in {delay:F1}s…");
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    internal static bool FlapActive => _flapActive;
    internal static int  FlapDropsLeft => _flapDropsLeft;

    internal static void StartFlap(int drops)
    {
        if (!EditorApplication.isPlaying || State != ConnectionState.Connected) return;
        _flapDropsLeft    = drops;
        _flapNextDropTime = EditorApplication.timeSinceStartup + FlapConnectedDuration;
        _flapActive       = true;
        Debug.Log($"{LOG_PREFIX} [Flap] Starting: {drops} drops, {FlapConnectedDuration}s connected each.");
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    internal static double SuppressPingUntil    => _suppressPingUntil;
    internal static int    SuppressPingDropCount => _suppressPingCount;

    internal static void StartPingSuppression(float seconds)
    {
        _suppressPing      = true;
        _suppressPingCount = 0;
        _suppressPingUntil = seconds > 0 ? EditorApplication.timeSinceStartup + seconds : -1;
        var durLabel = seconds > 0 ? $"for {seconds}s" : "indefinitely";
        Debug.Log($"{LOG_PREFIX} [PingTimeout] Suppressing PING responses {durLabel}.");
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    internal static void StopPingSuppression()
    {
        _suppressPing      = false;
        _suppressPingUntil = -1;
        Debug.Log($"{LOG_PREFIX} [PingTimeout] PING responses restored manually ({_suppressPingCount} PING(s) dropped).");
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    internal static void StopFlap()
    {
        _flapActive       = false;
        _flapNextDropTime = double.MaxValue;
        Debug.Log($"{LOG_PREFIX} [Flap] Cancelled.");
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    /// <summary>Re-subscribe to all tracked topics after a reconnect.</summary>
    private static void ResubscribeAll()
    {
        if (_client == null || !_client.IsConnected) return;
        string[] topics;
        lock (_lock) topics = _idsByTopic.Keys.ToArray();
        foreach (var topic in topics)
        {
            var filter = new MqttTopicFilterBuilder()
                .WithTopic(topic)
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
                .Build();
            _client.SubscribeAsync(filter);
        }
        if (topics.Length > 0)
            Debug.Log($"{LOG_PREFIX} Resubscribed to {topics.Length} topic(s) after reconnect.");
    }

    /// <summary>User/API disconnect: no auto-reconnect afterwards. Parameterless so
    /// reflection-based callers (OTTLabs MCP mqtt_driver_disconnect) can invoke it.</summary>
    internal static void Disconnect() => DisconnectInternal(suppressFutureReconnects: true);

    /// <summary>Clean MQTT disconnect (sends DISCONNECT packet to broker).</summary>
    private static void DisconnectInternal(bool suppressFutureReconnects = false)
    {
        if (suppressFutureReconnects) _suppressReconnect = true;
        _reconnectAt = -1;

        var clientToDispose = _client;
        _client      = null;
        _connecting  = false;
        State        = ConnectionState.Disconnected;

        if (clientToDispose == null) { UdonMQTTEditorSettingsWindow.RepaintIfOpen(); return; }

        // Disconnect gracefully, then dispose after the task completes
        if (clientToDispose.IsConnected)
        {
            clientToDispose.DisconnectAsync()
                .ContinueWith(_ =>
                {
                    try { clientToDispose.Dispose(); } catch { }
                });
        }
        else
        {
            try { clientToDispose.Dispose(); } catch { }
        }

        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    /// <summary>Force-drops the TCP connection without sending an MQTT DISCONNECT.
    /// Useful for testing how Udon handles an unexpected broker drop.</summary>
    private static void ForceDisconnect()
    {
        _suppressReconnect = false; // allow auto-reconnect after force drop
        _reconnectAt       = -1;

        var clientToDispose = _client;
        _client     = null;
        _connecting = false;
        State       = ConnectionState.Disconnected;

        if (clientToDispose != null)
        {
            try { clientToDispose.Dispose(); } catch { }
        }

        Debug.LogWarning($"{LOG_PREFIX} Force-disconnected (no MQTT DISCONNECT sent).");

        // Immediately schedule reconnect if in play mode
        if (EditorApplication.isPlaying)
        {
            State = ConnectionState.Reconnecting;
            ScheduleReconnect();
        }
        UdonMQTTEditorSettingsWindow.RepaintIfOpen();
    }

    // ── TLS helpers ────────────────────────────────────────────────────────────
    private static void TryEnableTls(object optionsBuilder, bool allowUntrusted)
    {
        try
        {
            var t = optionsBuilder.GetType();
            var withTls0 = t.GetMethod("WithTls", BindingFlags.Instance | BindingFlags.Public,
                null, Type.EmptyTypes, null);
            if (withTls0 != null) { withTls0.Invoke(optionsBuilder, null); return; }

            var tlsParamType =
                Type.GetType("MQTTnet.Client.Options.MqttClientOptionsBuilderTlsParameters, MQTTnet") ??
                Type.GetType("MQTTnet.Client.MqttClientOptionsBuilderTlsParameters, MQTTnet");

            if (tlsParamType == null)
            {
                Debug.LogWarning($"{LOG_PREFIX} TLS requested but TLS parameters type not found.");
                return;
            }

            var tlsParams = Activator.CreateInstance(tlsParamType);
            SetProp(tlsParams, "UseTls",                         true);
            SetProp(tlsParams, "AllowUntrustedCertificates",     allowUntrusted);
            SetProp(tlsParams, "IgnoreCertificateChainErrors",   allowUntrusted);
            SetProp(tlsParams, "IgnoreCertificateRevocationErrors", allowUntrusted);

            var withTls1 = t.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .FirstOrDefault(m => m.Name == "WithTls"
                    && m.GetParameters().Length == 1
                    && m.GetParameters()[0].ParameterType == tlsParamType);

            if (withTls1 != null) { withTls1.Invoke(optionsBuilder, new[] { tlsParams }); return; }
            Debug.LogWarning($"{LOG_PREFIX} TLS requested but could not bind WithTls(tlsParams).");
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"{LOG_PREFIX} TLS enable failed: {ex.Message}");
        }
    }

    private static void SetProp(object obj, string name, object value)
    {
        var p = obj.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
        if (p != null && p.CanWrite) p.SetValue(obj, value, null);
    }

    // ── Subscription tracking ─────────────────────────────────────────────────
    private static void TrackSub(int id, string topic)
    {
        lock (_lock)
        {
            _topicById[id] = topic;
            if (!_idsByTopic.TryGetValue(topic, out var set))
                _idsByTopic[topic] = set = new HashSet<int>();
            set.Add(id);
        }
    }

    private static void UntrackSub(int id)
    {
        lock (_lock)
        {
            if (!_topicById.TryGetValue(id, out var topic)) return;
            _topicById.Remove(id);
            if (_idsByTopic.TryGetValue(topic, out var set))
            {
                set.Remove(id);
                if (set.Count == 0) _idsByTopic.Remove(topic);
            }
        }
    }

    // ── Programmatic publish / simulate (settings window + OTTLabsMCP) ────────

    /// <summary>
    /// Publish a message through the connected broker client. Returns false when the
    /// driver is not connected (nothing sent). Used by the Test Publish window and the
    /// MCP endpoint <c>ott/mqtt_driver_publish</c> (reflected by name).
    /// </summary>
    internal static bool Publish(string topic, string payload, bool retain)
    {
        if (string.IsNullOrEmpty(topic)) return false;
        var client = _client;
        if (client == null || !client.IsConnected) return false;

        var msg = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(Encoding.UTF8.GetBytes(payload ?? ""))
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(retain)
            .Build();
        client.PublishAsync(msg).ContinueWith(t =>
        {
            EditorApplication.delayCall += () =>
            {
                if (t.IsFaulted)
                    Debug.LogError($"{LOG_PREFIX} Publish failed: {t.Exception?.GetBaseException()?.Message}");
                else
                    Debug.Log($"{LOG_PREFIX} Publish sent → {topic}");
            };
        });
        return true;
    }

    /// <summary>
    /// Simulate a received broker message without a connection: route the payload to
    /// every connection ID whose subscription filter matches the topic, TB2-framed —
    /// byte-identical to the real receive path. Returns how many connection IDs
    /// matched (0 = no subscription matched, nothing injected). Play mode only.
    /// Used by the "Publish (no connection)" button and the MCP endpoints
    /// <c>ott/mqtt_driver_simulate</c> / <c>ott/mqtt_manager_inject</c>.
    /// </summary>
    internal static int Simulate(string topic, string payload)
    {
        if (string.IsNullOrEmpty(topic)) return 0;
        int[] ids;
        lock (_lock)
        {
            ids = _idsByTopic
                .Where(kvp => TopicFilterMatches(kvp.Key, topic) && kvp.Value != null)
                .SelectMany(kvp => kvp.Value)
                .Distinct()
                .ToArray();
        }
        foreach (var id in ids)
            SendRecordToWorld(FrameData(id, payload ?? ""));
        return ids.Length;
    }

    // ── Editor → World injection ──────────────────────────────────────────────
    private static bool SendRecordToWorld(string record)
    {
        if (TryInjectLine(record)) return true;
        Debug.LogWarning($"{LOG_PREFIX} Could not inject into UdonMQTTManager.");
        return false;
    }

    /// <summary>Injects a decoded TB2 container into the manager's record parser.</summary>
    private static bool TryInjectLine(string container)
    {
        return TryInject("_editorInjectedLine", "_u_EditorConsumeInjectedLine", container);
    }


    private static bool TryInject(string field, string eventName, string value)
    {
        if (!EditorApplication.isPlaying) return false;
        try
        {
            // Exact-name match only — never inject into an arbitrary UdonBehaviour.
            var best = FindManagerBehaviour();
            if (best == null) return false;
            best.SetProgramVariable(field, value);
            best.SendCustomEvent(eventName);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"{LOG_PREFIX} Inject-to-UdonBehaviour failed: {ex.GetBaseException().Message}");
            return false;
        }
    }

    private static VRC.Udon.UdonBehaviour FindManagerBehaviour()
    {
        var udonBehaviours = UnityEngine.Object.FindObjectsOfType<VRC.Udon.UdonBehaviour>(true);
        if (udonBehaviours == null) return null;
        foreach (var ub in udonBehaviours)
        {
            if (ub == null) continue;
            if (!ub.gameObject.scene.IsValid() || !ub.gameObject.scene.isLoaded) continue;
            if (ub.gameObject.name == "UdonMQTT Manager") return ub;
        }
        return null;
    }

    // ── Settings window ────────────────────────────────────────────────────────
    [MenuItem("OTT Labs/UdonMQTT/Editor MQTT Settings…")]
    private static void OpenSettings() => UdonMQTTEditorSettingsWindow.ShowWindow();

    // ─────────────────────────────────────────────────────────────────────────
    private sealed class UdonMQTTEditorSettingsWindow : EditorWindow
    {
        private static UdonMQTTEditorSettingsWindow _instance;

        // Connection settings
        private string _host;
        private int    _port;
        private bool   _tls;
        private string _user;
        private string _pass;
        private bool   _allowUntrusted;

        // Test publish
        private string _testTopic   = "test/driver";
        private string _testPayload = "hello";
        private bool   _testRetain;
        private bool   _showTestPublish = true;

        // Scenario testing
        private bool   _showScenarios  = true;
        private int    _flapDropCount  = 3;
        private string _manualContainer = "m0,5:hello;";
        private int    _injectSubId;
        private string _injectPayload  = "hello";
        private bool   _showManualInject = true;

        // Subscriptions foldout
        private bool _showSubs = true;

        // Scroll
        private Vector2 _scroll;

        // Auto-repaint
        private double _nextRepaint;

        public static void ShowWindow()
        {
            var w = GetWindow<UdonMQTTEditorSettingsWindow>("UdonMQTT Settings");
            w.minSize = new Vector2(430, 480);
            w.Show();
        }

        public static void RepaintIfOpen()
        {
            if (_instance != null) _instance.Repaint();
        }

        private void OnEnable()
        {
            _instance = this;
            _host           = GetPrefString(PREF_HOST, "127.0.0.1");
            _port           = GetPrefInt(PREF_PORT, 1883);
            _tls            = GetPrefBool(PREF_TLS, false);
            _allowUntrusted = GetPrefBool(PREF_ALLOW_UNTRUSTED, true);
            _user           = GetPrefString(PREF_USER, "");
            _pass           = GetPrefString(PREF_PASS, "");
            EditorApplication.update += OnUpdate;
        }

        private void OnDisable()
        {
            if (_instance == this) _instance = null;
            EditorApplication.update -= OnUpdate;
        }

        private void OnUpdate()
        {
            // Light repaint polling so the status and reconnect countdown stay live
            if (EditorApplication.timeSinceStartup >= _nextRepaint)
            {
                _nextRepaint = EditorApplication.timeSinceStartup + 0.25;
                Repaint();
            }
        }

        private void OnGUI()
        {
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            DrawStatusPanel();
            EditorGUILayout.Space(4);
            DrawConnectionSettings();
            EditorGUILayout.Space(4);
            DrawScenarioTesting();
            EditorGUILayout.Space(4);
            DrawTestPublish();
            EditorGUILayout.Space(4);
            DrawSubscriptionList();
            EditorGUILayout.Space(8);
            DrawHelpBox();
            EditorGUILayout.EndScrollView();
        }

        // ── Status panel ──────────────────────────────────────────────────────
        private void DrawStatusPanel()
        {
            EditorGUILayout.LabelField("Connection Status", EditorStyles.boldLabel);

            Color stateColor;
            string stateLabel;
            switch (State)
            {
                case ConnectionState.Connected:
                    stateColor = new Color(0.2f, 0.8f, 0.2f);
                    stateLabel = "Connected";
                    break;
                case ConnectionState.Connecting:
                    stateColor = new Color(1f, 0.8f, 0f);
                    stateLabel = "Connecting…";
                    break;
                case ConnectionState.Reconnecting:
                    double remaining = Math.Max(0, _reconnectAt - EditorApplication.timeSinceStartup);
                    stateColor = new Color(1f, 0.5f, 0f);
                    stateLabel = _reconnectAt >= 0
                        ? $"Reconnecting (attempt {_reconnectAttempt}, {remaining:F1}s)"
                        : $"Reconnecting (attempt {_reconnectAttempt})";
                    break;
                default:
                    stateColor = new Color(0.8f, 0.2f, 0.2f);
                    stateLabel = "Disconnected";
                    break;
            }

            var prev = GUI.color;
            GUI.color = stateColor;
            EditorGUILayout.LabelField(stateLabel, EditorStyles.boldLabel);
            GUI.color = prev;

            EditorGUILayout.Space(4);
            using (new EditorGUILayout.HorizontalScope())
            {
                bool inPlay = EditorApplication.isPlaying;

                using (new EditorGUI.DisabledScope(!inPlay || State == ConnectionState.Connected))
                {
                    if (GUILayout.Button("Connect"))
                        Connect();
                }

                using (new EditorGUI.DisabledScope(!inPlay || State == ConnectionState.Disconnected))
                {
                    if (GUILayout.Button("Disconnect"))
                        Disconnect();
                }

                using (new EditorGUI.DisabledScope(!inPlay || (State == ConnectionState.Disconnected && _reconnectAt < 0)))
                {
                    if (GUILayout.Button("Force Drop"))
                        ForceDisconnect();
                }

                using (new EditorGUI.DisabledScope(!inPlay || State != ConnectionState.Reconnecting))
                {
                    if (GUILayout.Button("Reconnect Now"))
                        Connect();
                }

                using (new EditorGUI.DisabledScope(State != ConnectionState.Reconnecting))
                {
                    if (GUILayout.Button("Stop Retrying"))
                    {
                        _suppressReconnect = true;
                        _reconnectAt       = -1;
                        State              = ConnectionState.Disconnected;
                    }
                }
            }

            if (!EditorApplication.isPlaying)
                EditorGUILayout.HelpBox("Enter Play Mode to connect.", MessageType.None);
        }

        // ── Broker settings ───────────────────────────────────────────────────
        private void DrawConnectionSettings()
        {
            EditorGUILayout.LabelField("Broker", EditorStyles.boldLabel);
            _host = EditorGUILayout.TextField("Host", _host);
            _port = EditorGUILayout.IntField("Port", _port);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("Security", EditorStyles.boldLabel);
            _tls            = EditorGUILayout.Toggle("Use TLS", _tls);
            _allowUntrusted = EditorGUILayout.Toggle("Allow Untrusted", _allowUntrusted);

            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("Credentials (optional)", EditorStyles.boldLabel);
            _user = EditorGUILayout.TextField("Username", _user);
            _pass = EditorGUILayout.PasswordField("Password", _pass);

            EditorGUILayout.Space(8);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Save"))
                {
                    SetPrefString(PREF_HOST, _host);
                    SetPrefInt(PREF_PORT, _port);
                    SetPrefBool(PREF_TLS, _tls);
                    SetPrefBool(PREF_ALLOW_UNTRUSTED, _allowUntrusted);
                    SetPrefString(PREF_USER, _user ?? "");
                    SetPrefString(PREF_PASS, _pass ?? "");

                    if (EditorApplication.isPlaying && State != ConnectionState.Disconnected)
                    {
                        Debug.Log($"{LOG_PREFIX} Settings saved (this project only) — reconnecting with new settings.");
                        DisconnectInternal(suppressFutureReconnects: true);
                        Connect();
                    }
                    else
                    {
                        Debug.Log($"{LOG_PREFIX} Settings saved (this project only).");
                    }
                }

                if (GUILayout.Button("Defaults"))
                {
                    _host           = "127.0.0.1";
                    _port           = 1883;
                    _tls            = false;
                    _allowUntrusted = true;
                    _user           = "";
                    _pass           = "";
                }
            }
        }

        // ── Scenario testing ──────────────────────────────────────────────────
        private void DrawScenarioTesting()
        {
            _showScenarios = EditorGUILayout.Foldout(_showScenarios, "Scenario Testing", true, EditorStyles.foldoutHeader);
            if (!_showScenarios) return;

            using (new EditorGUI.IndentLevelScope())
            {
                // ── Connection Flap ───────────────────────────────────────────
                EditorGUILayout.LabelField("Connection Flap", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(
                    "Repeatedly force-drops and reconnects to stress-test your reconnect handling.",
                    MessageType.None);

                _flapDropCount         = EditorGUILayout.IntSlider("Drops", _flapDropCount, 1, 20);
                FlapConnectedDuration  = EditorGUILayout.Slider("Stay connected (s)", FlapConnectedDuration, 1f, 30f);

                using (new EditorGUILayout.HorizontalScope())
                {
                    bool canStart = EditorApplication.isPlaying
                        && State == ConnectionState.Connected
                        && !FlapActive;

                    using (new EditorGUI.DisabledScope(!canStart))
                    {
                        if (GUILayout.Button("Start Flap Test"))
                            StartFlap(_flapDropCount);
                    }

                    using (new EditorGUI.DisabledScope(!FlapActive))
                    {
                        if (GUILayout.Button("Stop"))
                            StopFlap();
                    }
                }

                if (FlapActive)
                {
                    double remaining = Math.Max(0, _flapNextDropTime - EditorApplication.timeSinceStartup);
                    string countdown = State == ConnectionState.Connected
                        ? $"next drop in {remaining:F1}s"
                        : "waiting for reconnect…";
                    EditorGUILayout.HelpBox(
                        $"Running — {FlapDropsLeft} drop(s) remaining, {countdown}",
                        MessageType.Warning);
                }

                EditorGUILayout.Space(8);

                // ── Message Blackhole ─────────────────────────────────────────
                EditorGUILayout.LabelField("Message Blackhole", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(
                    "Silently discards all incoming MQTT messages before they reach Udon, without disconnecting.",
                    MessageType.None);

                using (new EditorGUILayout.HorizontalScope())
                {
                    var prevColor = GUI.color;
                    if (_blackholeActive) GUI.color = new Color(1f, 0.45f, 0.45f);
                    _blackholeActive = EditorGUILayout.ToggleLeft(
                        _blackholeActive ? "Blackhole ACTIVE — messages dropped" : "Blackhole inactive",
                        _blackholeActive);
                    GUI.color = prevColor;

                    using (new EditorGUI.DisabledScope(_blackholeDropCount == 0))
                    {
                        if (GUILayout.Button("Reset", GUILayout.Width(60)))
                            _blackholeDropCount = 0;
                    }
                }

                if (_blackholeDropCount > 0)
                    EditorGUILayout.LabelField($"Dropped: {_blackholeDropCount} message(s)", EditorStyles.miniLabel);

                EditorGUILayout.Space(8);

                // ── Manual Container Inject (TB2) ─────────────────────────────
                _showManualInject = EditorGUILayout.Foldout(_showManualInject, "Manual Container Inject", true);
                if (_showManualInject)
                {
                    using (new EditorGUI.IndentLevelScope())
                    {
                        EditorGUILayout.HelpBox(
                            "Injects a TB2 container (m<id>,<len>:<payload>; records) directly into " +
                            "UdonMQTTManager, bypassing MQTT entirely.",
                            MessageType.None);
                        _manualContainer = EditorGUILayout.TextArea(_manualContainer, GUILayout.Height(52));

                        using (new EditorGUI.DisabledScope(
                            !EditorApplication.isPlaying || string.IsNullOrWhiteSpace(_manualContainer)))
                        {
                            if (GUILayout.Button("Inject Container"))
                            {
                                bool injected = TryInjectLine(_manualContainer);
                                if (injected)
                                    Debug.Log($"{LOG_PREFIX} [Manual] Injected: {_manualContainer}");
                                else
                                    Debug.LogWarning($"{LOG_PREFIX} [Manual] Inject failed — UdonMQTTManager not found.");
                            }
                        }

                        EditorGUILayout.Space(4);

                        // Quick-fill buttons for common record types
                        EditorGUILayout.LabelField("Quick fill:", EditorStyles.miniLabel);
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            if (GUILayout.Button("msg", EditorStyles.miniButton))
                                _manualContainer = FrameData(_injectSubId, _injectPayload);
                            if (GUILayout.Button("key", EditorStyles.miniButton))
                                _manualContainer = FrameKey(_connectionKey);
                            if (GUILayout.Button("sub-ok", EditorStyles.miniButton))
                                _manualContainer = FrameAck('s', _injectSubId);
                            if (GUILayout.Button("unsub-ok", EditorStyles.miniButton))
                                _manualContainer = FrameAck('u', _injectSubId);
                            if (GUILayout.Button("16-batch", EditorStyles.miniButton))
                            {
                                var sb = new StringBuilder();
                                for (int i = 0; i < 16; i++)
                                    sb.Append(FrameData(_injectSubId, _injectPayload + "-" + i));
                                _manualContainer = sb.ToString();
                            }
                        }

                        EditorGUILayout.Space(6);

                        // Per-subscription inject shortcut
                        EditorGUILayout.LabelField("Inject to subscription ID", EditorStyles.boldLabel);
                        using (new EditorGUILayout.HorizontalScope())
                        {
                            EditorGUILayout.LabelField("ID", GUILayout.Width(20));
                            _injectSubId = EditorGUILayout.IntField(_injectSubId, GUILayout.Width(55));
                            EditorGUILayout.LabelField("Payload", GUILayout.Width(48));
                            _injectPayload = EditorGUILayout.TextField(_injectPayload);
                        }

                        // Show the topic this ID maps to (if known)
                        string mappedTopic = null;
                        lock (_lock) _topicById.TryGetValue(_injectSubId, out mappedTopic);
                        if (mappedTopic != null)
                            EditorGUILayout.LabelField($"→ {mappedTopic}", EditorStyles.miniLabel);

                        using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying))
                        {
                            if (GUILayout.Button("Inject Message"))
                            {
                                SendRecordToWorld(FrameData(_injectSubId, _injectPayload));
                                Debug.Log($"{LOG_PREFIX} [Inject] id={_injectSubId} payload={_injectPayload}");
                            }
                        }
                    }
                }

                EditorGUILayout.Space(8);

                // ── Ping Timeout Simulation ───────────────────────────────────
                EditorGUILayout.LabelField("Ping Timeout Simulation", EditorStyles.boldLabel);
                EditorGUILayout.HelpBox(
                    "Suppresses the editor's PING response. Udon sends PING to receive the " +
                    "session key; when suppressed it never gets one, so all subsequent keyed " +
                    "commands (SUB/PUB/UNSUB) are silently rejected — simulating an " +
                    "unresponsive editor bridge or a PINGRESP timeout.",
                    MessageType.None);

                PingSuppressionDuration = EditorGUILayout.Slider(
                    "Duration (s, 0 = forever)", PingSuppressionDuration, 0f, 60f);

                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying || _suppressPing))
                    {
                        if (GUILayout.Button("Start Suppression"))
                            StartPingSuppression(PingSuppressionDuration);
                    }

                    using (new EditorGUI.DisabledScope(!_suppressPing))
                    {
                        if (GUILayout.Button("Restore Now"))
                            StopPingSuppression();
                    }
                }

                if (_suppressPing)
                {
                    string status;
                    if (SuppressPingUntil >= 0)
                    {
                        double left = Math.Max(0, SuppressPingUntil - EditorApplication.timeSinceStartup);
                        status = $"PING suppressed — restores in {left:F1}s  ({SuppressPingDropCount} PING(s) dropped)";
                    }
                    else
                    {
                        status = $"PING suppressed indefinitely  ({SuppressPingDropCount} PING(s) dropped)";
                    }
                    EditorGUILayout.HelpBox(status, MessageType.Warning);
                }
            }
        }

        // ── Test publish ──────────────────────────────────────────────────────
        private void DrawTestPublish()
        {
            _showTestPublish = EditorGUILayout.Foldout(_showTestPublish, "Test Publish", true, EditorStyles.foldoutHeader);
            if (!_showTestPublish) return;

            using (new EditorGUI.IndentLevelScope())
            {
                _testTopic   = EditorGUILayout.TextField("Topic", _testTopic);
                _testPayload = EditorGUILayout.TextField("Payload", _testPayload);
                _testRetain  = EditorGUILayout.Toggle("Retain", _testRetain);

                EditorGUILayout.Space(4);
                using (new EditorGUILayout.HorizontalScope())
                {
                    using (new EditorGUI.DisabledScope(_client == null || !_client.IsConnected
                                                       || string.IsNullOrEmpty(_testTopic)))
                    {
                        if (GUILayout.Button("Publish"))
                        {
                            if (!Publish(_testTopic, _testPayload, _testRetain))
                                Debug.LogWarning($"{LOG_PREFIX} Test publish skipped — not connected.");
                        }

                        if (GUILayout.Button("Publish (no connection)"))
                        {
                            // Simulates a received message: routes to every ID subscribed to the topic
                            Debug.Log($"{LOG_PREFIX} [Simulate] Publish while disconnected → {_testTopic} : {_testPayload}");
                            if (Simulate(_testTopic, _testPayload) == 0)
                                Debug.LogWarning($"{LOG_PREFIX} [Simulate] No subscription matches '{_testTopic}' — nothing injected.");
                        }
                    }
                }

                EditorGUILayout.HelpBox(
                    "\"Publish (no connection)\" injects the payload directly into UdonMQTTManager " +
                    "without going through the broker, simulating a received message for testing.",
                    MessageType.None);
            }
        }

        // ── Active subscriptions ──────────────────────────────────────────────
        private void DrawSubscriptionList()
        {
            int subCount;
            string[] topics;
            lock (_lock)
            {
                subCount = _topicById.Count;
                topics   = _idsByTopic.Keys.OrderBy(s => s).ToArray();
            }

            _showSubs = EditorGUILayout.Foldout(_showSubs,
                $"Active Subscriptions ({subCount} handle(s), {topics.Length} filter(s))",
                true, EditorStyles.foldoutHeader);

            if (!_showSubs) return;

            using (new EditorGUI.IndentLevelScope())
            {
                if (topics.Length == 0)
                {
                    EditorGUILayout.LabelField("(none)", EditorStyles.miniLabel);
                }
                else
                {
                    foreach (var t in topics)
                    {
                        int[] ids;
                        lock (_lock)
                            ids = _idsByTopic.TryGetValue(t, out var set) ? set.ToArray() : Array.Empty<int>();

                        EditorGUILayout.LabelField($"{t}  →  [{string.Join(", ", ids)}]",
                            EditorStyles.miniLabel);
                    }
                }
            }
        }

        // ── Info box ──────────────────────────────────────────────────────────
        private void DrawHelpBox()
        {
            EditorGUILayout.HelpBox(
                "Editor MQTT bridge:\n" +
                "• Reads [UdonMQTT] log lines from Udon and performs MQTT actions\n" +
                "• Injects received messages directly into UdonMQTTManager\n" +
                "• Auto-reconnects with exponential backoff on unexpected disconnection\n" +
                "• Force Drop: closes TCP without MQTT DISCONNECT (tests unexpected loss)\n" +
                "• Publish (no connection): bypasses broker to test Udon message handling",
                MessageType.Info);
        }
    }
}
#endif
