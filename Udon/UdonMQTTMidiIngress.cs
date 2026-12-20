using UdonSharp;
using UnityEngine;

// UdonMQTT MIDI ingress: the bridge sends TB2 containers over a virtual MIDI port (VRChat started with
// --midi=<port name>) as framed Note On / Note Off / Control Change events; this behaviour reassembles them
// and hands every complete container to the manager's record parser. It needs a VRC Midi Listener with
// Note On, Note Off and CC enabled on the same GameObject, pointing at this behaviour.
//
// Frame layout (the bridge sends one frame and waits for its acknowledgement before the next):
//   header   CC                channel = 8 | SOL<<2 | EOL<<1 | len>>7, number = seq (0..127), value = len & 127
//   data     Note On/Note Off  19 bits per event: number (bits 0..6), velocity (7..13), channel (14..17),
//                              bit 18 set for Note Off. Payload bytes are packed LSB first; the last
//                              event is zero padded. Event count = ceil(len * 8 / 19).
//   trailer  CC                channel = checksum >> 14 (bit 3 clear), number = checksum & 127,
//                              value = (checksum >> 7) & 127
//   checksum = Fletcher-16 over seq, flags (SOL<<1 | EOL), len and the payload bytes.
// SOL starts a new container, EOL completes it; a container may span many frames.
//
// Acknowledgements are log lines the bridge tails:
//   [UdonMQTT] MACK <seq>   frame accepted (repeated for a duplicate, whose payload is dropped)
//   [UdonMQTT] MNAK <seq>   frame arrived incomplete or corrupt; the bridge resends it right away
//   [UdonMQTT] MRDY <seq>   once per readyIntervalSeconds without traffic, checked again a few rendered frames
//                           later and after any frame time hike: the last accepted seq, -1 = none
//
// VRChat's PortMidi adapter reads at most 128 events per frame and overruns its buffer beyond that, so the
// bridge caps a frame at 64 events: even a frame and its resend waiting together stay within the limit.
[UdonBehaviourSyncMode(BehaviourSyncMode.None)]
public class UdonMQTTMidiIngress : UdonSharpBehaviour
{
    const string DATA_PREFIX = "[UdonMQTT]";
    const string LOG_PREFIX = "[UdonMQTTMidi]";
    const int MAX_FRAME_BYTES = 255;
    const int MAX_LINE_BYTES = 16384;

    [SerializeField, Tooltip("The UdonMQTT Manager that receives the containers (empty = the manager this object sits under). Only its active ingress client listens to MIDI.")]
    private UdonMQTTManager mqttManager;
    [SerializeField, Tooltip("Seconds without traffic between MRDY lines (the bridge's loss recovery)")]
    private float readyIntervalSeconds = 1f;
    [SerializeField, Tooltip("Log every frame and container")]
    private bool debugMode = false;

    private byte[] _frameBuf;
    private byte[] _lineBuf;
    private char[] _charBuf;
    private int _lineLen;
    private bool _lineOverflow;

    private bool _inFrame;
    private int _seq;
    private int _flags;
    private int _len;
    private int _count;
    private int _events;
    private int _acc;
    private int _accBits;
    private int _lastSeq = -1;
    private float _lastActivity;
    private bool _readyLoopArmed;

    // An idle tick logs MRDY only after a check a few rendered frames later, and only when those frames
    // came quickly: MIDI events that waited during a frame time hike reach this behaviour after the
    // first frame that follows it, and an MRDY in that frame would report a frame missing that is about
    // to arrive. Every hike between the tick and the check moves the check past it.
    const int READY_CONFIRM_FRAMES = 2;
    const float READY_CONFIRM_MAX_SECONDS = 0.5f;
    const int READY_CONFIRM_MAX_RETRIES = 10;
    private float _readyConfirmStart;
    private int _readyConfirmRetries;

    private int _framesOk;
    private int _framesBad;
    private int _framesDup;
    private int _linesOk;
    private int _linesBad;
    private int _bytesOk;
    private int _lastLineBytes;

    public int FramesOk { get { return _framesOk; } }
    public int FramesBad { get { return _framesBad; } }
    public int FramesDuplicate { get { return _framesDup; } }
    public int LinesOk { get { return _linesOk; } }
    public int LinesBad { get { return _linesBad; } }
    public int BytesOk { get { return _bytesOk; } }
    public int LastLineBytes { get { return _lastLineBytes; } }
    public int LastSeq { get { return _lastSeq; } }

    void Start()
    {
        // the Manager prefab carries this behaviour on a child object
        if (mqttManager == null) mqttManager = GetComponentInParent<UdonMQTTManager>();
        _u_Init();
        _lastActivity = Time.realtimeSinceStartup;
        _u_ArmReadyLoop();
    }

    private void _u_Init()
    {
        if (_frameBuf == null)
        {
            _frameBuf = new byte[MAX_FRAME_BYTES];
            _lineBuf = new byte[MAX_LINE_BYTES];
            _charBuf = new char[MAX_LINE_BYTES];
        }
    }

    private bool _u_Active()
    {
        return mqttManager != null && mqttManager.IsAuthorized;
    }

    public override void MidiNoteOn(int channel, int number, int velocity)
    {
        _u_Data(channel, number, velocity, 0);
    }

    public override void MidiNoteOff(int channel, int number, int velocity)
    {
        _u_Data(channel, number, velocity, 1);
    }

    public override void MidiControlChange(int channel, int number, int value)
    {
        if (!_u_Active()) return;
        _u_Init();
        if ((channel & 8) != 0) _u_Header(channel, number, value);
        else _u_Trailer(channel, number, value);
    }

    private void _u_Header(int channel, int number, int value)
    {
        if (_inFrame)
        {
            // the previous frame never got its trailer: it is lost, the bridge resends it after MRDY
            _framesBad++;
            if (debugMode) Debug.Log(LOG_PREFIX + " Frame " + _seq + " cut off by the next header.");
        }
        _inFrame = true;
        _seq = number;
        _flags = (channel >> 1) & 3;
        _len = ((channel & 1) << 7) | value;
        _count = 0;
        _events = 0;
        _acc = 0;
        _accBits = 0;
    }

    private void _u_Data(int channel, int number, int velocity, int noteOff)
    {
        if (!_inFrame) return;
        _events++;
        _acc |= (number | (velocity << 7) | (channel << 14) | (noteOff << 18)) << _accBits;
        _accBits += 19;
        while (_accBits >= 8)
        {
            if (_count < _len) _frameBuf[_count] = (byte)(_acc & 0xFF);
            _count++;
            _acc = _acc >> 8;
            _accBits -= 8;
        }
    }

    private void _u_Trailer(int channel, int number, int value)
    {
        if (!_inFrame) return;
        _inFrame = false;

        int received = number | (value << 7) | ((channel & 3) << 14);
        int expectedEvents = (_len * 8 + 18) / 19;
        if (_events != expectedEvents || received != _u_Checksum())
        {
            _framesBad++;
            Debug.Log(DATA_PREFIX + " MNAK " + _seq);
            if (debugMode) Debug.Log(LOG_PREFIX + " Frame " + _seq + " rejected: " + _events + "/" + expectedEvents + " events, checksum " + received + " vs " + _u_Checksum());
            return;
        }

        _lastActivity = Time.realtimeSinceStartup;
        if (_seq == _lastSeq)
        {
            _framesDup++;
            Debug.Log(DATA_PREFIX + " MACK " + _seq);
            return;
        }
        _lastSeq = _seq;
        _framesOk++;
        _bytesOk += _len;

        if ((_flags & 2) != 0)
        {
            _lineLen = 0;
            _lineOverflow = false;
        }
        if (_lineLen + _len > MAX_LINE_BYTES)
        {
            _lineOverflow = true;
        }
        else
        {
            for (int i = 0; i < _len; i++) _lineBuf[_lineLen + i] = _frameBuf[i];
            _lineLen += _len;
        }
        Debug.Log(DATA_PREFIX + " MACK " + _seq);

        if ((_flags & 1) != 0)
        {
            if (_lineOverflow)
            {
                _linesBad++;
                Debug.Log(DATA_PREFIX + " BADLINE l");
            }
            else
            {
                _linesOk++;
                _lastLineBytes = _lineLen;
                string container = _u_DecodeUtf8(_lineLen);
                if (debugMode) Debug.Log(LOG_PREFIX + " Container (" + _lineLen + " bytes): " + container);
                mqttManager._u_IngestContainer(container);
            }
            _lineLen = 0;
            _lineOverflow = false;
        }
    }

    private int _u_Checksum()
    {
        int s1 = _seq % 255;
        int s2 = s1;
        s1 = (s1 + _flags) % 255;
        s2 = (s2 + s1) % 255;
        s1 = (s1 + _len) % 255;
        s2 = (s2 + s1) % 255;
        for (int i = 0; i < _len; i++)
        {
            s1 = (s1 + _frameBuf[i]) % 255;
            s2 = (s2 + s1) % 255;
        }
        return (s2 << 8) | s1;
    }

    // UTF-8 to UTF-16 with the same rules as the manager's keyboard decoder: invalid sequences, surrogate-range
    // and out-of-range code points are dropped, so a corrupt container can never hand invalid UTF-16 on.
    private string _u_DecodeUtf8(int length)
    {
        int need = 0;
        int cp = 0;
        int outLen = 0;
        for (int i = 0; i < length; i++)
        {
            int b = _lineBuf[i];
            if (need == 0)
            {
                if (b < 0x80)
                {
                    _charBuf[outLen] = (char)b;
                    outLen++;
                }
                else if (b >= 0xC0 && b < 0xE0)
                {
                    cp = b & 0x1F;
                    need = 1;
                }
                else if (b >= 0xE0 && b < 0xF0)
                {
                    cp = b & 0x0F;
                    need = 2;
                }
                else if (b >= 0xF0 && b < 0xF8)
                {
                    cp = b & 0x07;
                    need = 3;
                }
            }
            else if (b >= 0x80 && b < 0xC0)
            {
                cp = (cp << 6) | (b & 0x3F);
                need--;
                if (need == 0)
                {
                    if (cp >= 0x10000 && cp <= 0x10FFFF)
                    {
                        int t = cp - 0x10000;
                        _charBuf[outLen] = (char)(0xD800 + (t >> 10));
                        outLen++;
                        _charBuf[outLen] = (char)(0xDC00 + (t & 0x3FF));
                        outLen++;
                    }
                    else if (cp < 0xD800 || (cp >= 0xE000 && cp < 0x10000))
                    {
                        _charBuf[outLen] = (char)cp;
                        outLen++;
                    }
                }
            }
            else
            {
                need = 0;
            }
        }
        return new string(_charBuf, 0, outLen);
    }

    private void _u_ArmReadyLoop()
    {
        if (_readyLoopArmed) return;
        _readyLoopArmed = true;
        SendCustomEventDelayedSeconds(nameof(_u_ReadyTick), readyIntervalSeconds);
    }

    public void _u_ReadyTick()
    {
        if (_u_Active() && Time.realtimeSinceStartup - _lastActivity >= readyIntervalSeconds)
        {
            // the loop stays armed through the check
            _readyConfirmStart = Time.realtimeSinceStartup;
            _readyConfirmRetries = 0;
            SendCustomEventDelayedFrames(nameof(_u_ReadyConfirm), READY_CONFIRM_FRAMES);
            return;
        }
        _readyLoopArmed = false;
        _u_ArmReadyLoop();
    }

    public void _u_ReadyConfirm()
    {
        float now = Time.realtimeSinceStartup;
        if (now - _readyConfirmStart > READY_CONFIRM_MAX_SECONDS && _readyConfirmRetries < READY_CONFIRM_MAX_RETRIES)
        {
            // a frame time hike fell between the tick and now: check again a few frames after it
            _readyConfirmRetries++;
            _readyConfirmStart = now;
            SendCustomEventDelayedFrames(nameof(_u_ReadyConfirm), READY_CONFIRM_FRAMES);
            return;
        }
        if (_u_Active() && now - _lastActivity >= readyIntervalSeconds)
        {
            Debug.Log(DATA_PREFIX + " MRDY " + _lastSeq);
        }
        _readyLoopArmed = false;
        _u_ArmReadyLoop();
    }
}
