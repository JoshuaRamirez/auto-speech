using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace AutoSpeech;

/// <summary>
/// The daemon's one persistent audio output: an AudioToolbox output AudioQueue (mono, 16-bit signed LPCM at
/// <see cref="Wav.SampleRate"/>) that stays running across clips and plays silence when no clip is loaded,
/// so a Bluetooth headset never clips the start or end of a line. Callbacks run on AudioQueue's own thread;
/// all shared state is guarded by <see cref="Gate"/>. Positions count samples of the current clip that sat in
/// buffers the queue has handed back (played out).
/// </summary>
public static unsafe class AudioOut
{
    const string AudioToolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
    const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    const int BufferCount = 5;
    const int BufferMs = 40;
    const int BufferSamples = Wav.SampleRate * BufferMs / 1000;
    const int FadeSamples = Wav.SampleRate * 8 / 1000;
    const int WakeSilenceSamples = Wav.SampleRate * 250 / 1000;

    static readonly Lock Gate = new();

    // Queue.
    static nint queue;
    static bool running;
    static bool closing;
    static readonly nint[] buffers = new nint[BufferCount];
    static readonly long[] bufferGen = new long[BufferCount];
    static readonly int[] bufferEnd = new int[BufferCount];
    static readonly bool[] bufferLast = new bool[BufferCount];
    static bool wakePending = true;

    // Current clip.
    static short[]? clip;
    static Action<long>? onFinished;
    static long gen;
    static int readPos;
    static int playedPos;
    static bool lastQueued;
    static bool paused;
    static int leadSilence;
    static int fadeIn;
    static short[]? tail;
    static int tailPos;

    // Telemetry.
    static long underruns;
    static long callbacks;
    static long lastCallbackTicks;
    static double maxCallbackGapMs;
    static long startTicks;
    static double startupMs;
    static long lastActiveTicks = Stopwatch.GetTimestamp();

    /// <summary>Number of AudioQueue callbacks since the process started (test hook).</summary>
    internal static int CallbackCount;

    public static bool Paused { get { lock (Gate) return clip != null && paused; } }

    public static bool ClipActive { get { lock (Gate) return clip != null; } }

    public static long PositionMs { get { lock (Gate) return clip == null ? 0 : SamplesToMs(playedPos); } }

    public static long DurationMs { get { lock (Gate) return clip == null ? 0 : SamplesToMs(clip.Length); } }

    /// <summary>Create and start the queue if it is not open. Throws InvalidOperationException on failure.</summary>
    public static void Open()
    {
        // Read the default device before taking the lock: Core Audio calls stay off the callback's lock.
        uint device = CurrentDefaultDevice();
        if (NullSinkRequested)
        {
            OpenNull(device);
            return;
        }
        lock (Gate)
        {
            if (queue != 0)
                return;

            var format = new AudioStreamBasicDescription
            {
                SampleRate = Wav.SampleRate,
                FormatId = 0x6C70636D, // 'lpcm'
                FormatFlags = 4 | 8,   // signed integer | packed
                BytesPerPacket = 2,
                FramesPerPacket = 1,
                BytesPerFrame = 2,
                ChannelsPerFrame = 1,
                BitsPerChannel = 16,
            };
            nint q;
            int status = AudioQueueNewOutput(&format, &OnBuffer, null, 0, 0, 0, &q);
            if (status != 0)
                Fail("AudioQueueNewOutput", status);

            for (int i = 0; i < BufferCount; i++)
            {
                nint buffer;
                status = AudioQueueAllocateBuffer(q, BufferSamples * 2, &buffer);
                if (status != 0)
                {
                    AudioQueueDispose(q, 1);
                    Fail("AudioQueueAllocateBuffer", status);
                }
                buffers[i] = buffer;
            }

            queue = q;
            queueDevice = device;
            closing = false;
            if (wakePending && clip != null)
            {
                leadSilence = WakeSilenceSamples;
                wakePending = false;
            }
            for (int i = 0; i < BufferCount; i++)
            {
                Fill(i);
                status = AudioQueueEnqueueBuffer(q, buffers[i], 0, null);
                if (status != 0)
                {
                    queue = 0;
                    AudioQueueDispose(q, 1);
                    Fail("AudioQueueEnqueueBuffer", status);
                }
            }

            lastCallbackTicks = 0;
            startTicks = Stopwatch.GetTimestamp();
            status = AudioQueueStart(q, null);
            if (status != 0)
            {
                queue = 0;
                AudioQueueDispose(q, 1);
                Fail("AudioQueueStart", status);
            }
            running = true;
            lastActiveTicks = Stopwatch.GetTimestamp();
        }
        // Follow the default output and its death from the first open on (outside the lock: it reads Core Audio).
        EnsureDeviceListeners();
    }

    /// <summary>The handle the null sink stands in for an AudioQueue with; never a real queue.</summary>
    const nint NullQueue = -1;

    /// <summary>Play to nothing at real speed: when AUTO_SPEECH_SINK=null, and always for a test instance (one started
    /// with its own AUTO_SPEECH_TMP_ROOT or AUTO_SPEECH_HOME) unless AUTO_SPEECH_LIVE_AUDIO=1 asks for the real speaker
    /// explicitly. So a test daemon cannot make a sound by mistake ("kill all the testing audio", 11 Dec 2026).</summary>
    internal static bool NullSinkRequested => SinkIsNull(
        Environment.GetEnvironmentVariable("AUTO_SPEECH_SINK"),
        Paths.Env("AUTO_SPEECH_TMP_ROOT") is not null || Paths.Env("AUTO_SPEECH_HOME") is not null,
        Environment.GetEnvironmentVariable("AUTO_SPEECH_LIVE_AUDIO"));

    /// <summary>The guard behind <see cref="NullSinkRequested"/>, from its three inputs.</summary>
    internal static bool SinkIsNull(string? sink, bool testInstance, string? liveAudio) =>
        sink == "null" || (testInstance && liveAudio != "1");

    static Thread? nullClock;

    /// <summary>Open the null sink: the same buffers, fills and positions as the AudioQueue, but a clock thread
    /// hands each buffer back after its 40 ms instead of the audio hardware, so lines take their real time and
    /// nothing reaches a speaker. No device listeners: a device change has nothing to move.</summary>
    static void OpenNull(uint device)
    {
        lock (Gate)
        {
            if (queue != 0)
                return;
            for (int i = 0; i < BufferCount; i++)
            {
                if (buffers[i] != 0)
                    continue;
                var b = (AudioQueueBuffer*)NativeMemory.AllocZeroed((nuint)sizeof(AudioQueueBuffer));
                b->AudioDataBytesCapacity = BufferSamples * 2;
                b->AudioData = NativeMemory.AllocZeroed(BufferSamples * 2);
                buffers[i] = (nint)b;
            }
            queue = NullQueue;
            queueDevice = device;
            closing = false;
            if (wakePending && clip != null)
            {
                leadSilence = WakeSilenceSamples;
                wakePending = false;
            }
            for (int i = 0; i < BufferCount; i++)
                Fill(i);
            lastCallbackTicks = 0;
            startTicks = Stopwatch.GetTimestamp();
            running = true;
            lastActiveTicks = Stopwatch.GetTimestamp();
            nullClock = new Thread(NullClock) { IsBackground = true, Name = "auto-speech null sink" };
            nullClock.Start();
        }
    }

    /// <summary>The null sink's hardware: every 40 ms the oldest buffer has "played" and comes back, in turn.</summary>
    static void NullClock()
    {
        long start = Stopwatch.GetTimestamp();
        for (long k = 1; ; k++)
        {
            var wait = TimeSpan.FromMilliseconds(k * BufferMs) - Stopwatch.GetElapsedTime(start);
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            nint buffer;
            lock (Gate)
            {
                if (queue != NullQueue || closing)
                    return;
                buffer = buffers[(int)((k - 1) % BufferCount)];
            }
            BufferDone(NullQueue, (AudioQueueBuffer*)buffer);
        }
    }

    /// <summary>Load a new clip from sample 0 (replacing any current one without calling its callback).
    /// onFinished(heardMs) runs once on a ThreadPool thread after the clip's last sample has played.</summary>
    public static void Play(short[] pcm, Action<long> onFinished)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        ArgumentNullException.ThrowIfNull(onFinished);
        bool needOpen;
        lock (Gate)
        {
            StartTail();
            clip = pcm;
            AudioOut.onFinished = onFinished;
            gen++;
            readPos = 0;
            playedPos = 0;
            lastQueued = false;
            paused = false;
            fadeIn = 0;
            leadSilence = 0;
            lastActiveTicks = Stopwatch.GetTimestamp();
            needOpen = queue == 0;
            if (!needOpen && wakePending)
                wakePending = false;
        }
        if (needOpen)
            Open();
    }

    /// <summary>Drop the current clip now (with a short fade-out) and return the heard milliseconds.
    /// The clip's callback is not called. Returns 0 if no clip is loaded.</summary>
    public static long StopClip()
    {
        lock (Gate)
        {
            if (clip == null)
                return 0;
            long heard = SamplesToMs(playedPos);
            StartTail();
            ClearClip();
            return heard;
        }
    }

    /// <summary>Pause the current clip: the queue keeps running on silence and the position holds.</summary>
    public static void Pause()
    {
        lock (Gate)
        {
            if (clip == null || paused)
                return;
            readPos += StartTail();
            paused = true;
        }
    }

    public static void Resume()
    {
        lock (Gate)
        {
            if (clip == null || !paused)
                return;
            paused = false;
            fadeIn = FadeSamples;
            lastActiveTicks = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>Move within the current clip (clamped). Relative seeks start from the played position.</summary>
    public static void Seek(double seconds, bool relative)
    {
        lock (Gate)
        {
            if (clip == null)
                return;
            double baseSamples = relative ? playedPos : 0;
            double target = baseSamples + seconds * Wav.SampleRate;
            int to = (int)Math.Clamp(target, 0, clip.Length);
            MoveTo(to);
        }
    }

    /// <summary>Jump to the end of the current clip; its onFinished fires once the queue has played out.</summary>
    public static void SeekEnd()
    {
        lock (Gate)
        {
            if (clip == null)
                return;
            MoveTo(clip.Length);
        }
    }

    public static void Restart() => Seek(0, false);

    /// <summary>Stop and dispose the queue when no clip has been active for <paramref name="idle"/>.
    /// The next clip after a close gets 250 ms of leading silence so a waking Bluetooth link keeps its first word.</summary>
    public static void CloseIfIdle(TimeSpan idle)
    {
        lock (Gate)
        {
            if (queue == 0 || clip != null || Stopwatch.GetElapsedTime(lastActiveTicks) < idle)
                return;
        }
        if (CloseQueue())
            Daemon.Log($"audio: output closed after {idle.TotalSeconds:0} s idle");
    }

    /// <summary>Stop and dispose the open queue (if any). The clip, if one is loaded, stays loaded. Returns
    /// whether a queue was closed.</summary>
    internal static bool CloseQueue()
    {
        nint q;
        lock (Gate)
        {
            if (queue == 0 || closing)
                return false;
            q = queue;
            closing = true;
        }

        if (q == NullQueue)
        {
            // Outside the lock, like a synchronous stop: the clock thread takes the lock and sees closing.
            if (nullClock is { } clock && clock != Thread.CurrentThread)
                clock.Join();
            lock (Gate)
            {
                queue = 0;
                running = false;
                closing = false;
                wakePending = true;
                tail = null;
                nullClock = null;
            }
            return true;
        }

        // Outside the lock: a synchronous stop waits for the callback thread, which takes the lock.
        int status = AudioQueueStop(q, 1);
        if (status != 0)
            Daemon.Log($"audio: AudioQueueStop failed OSStatus {status}");
        status = AudioQueueDispose(q, 1);
        if (status != 0)
            Daemon.Log($"audio: AudioQueueDispose failed OSStatus {status}");

        lock (Gate)
        {
            queue = 0;
            running = false;
            closing = false;
            wakePending = true;
            tail = null;
            Array.Clear(buffers);
        }
        return true;
    }

    // ---- output device changes ----

    public const string DeviceActionNone = "none";
    public const string DeviceActionClose = "close";
    public const string DeviceActionReopen = "reopen";
    public const string EventDefaultChanged = "default-output-changed";
    public const string EventAliveChanged = "device-alive-changed";

    const uint SelDefaultOutput = 0x644F7574; // 'dOut' kAudioHardwarePropertyDefaultOutputDevice
    const uint SelDeviceIsAlive = 0x6C69766E; // 'livn' kAudioDevicePropertyDeviceIsAlive
    const uint ScopeGlobal = 0x676C6F62;      // 'glob'

    // Device events run one at a time; the listener bookkeeping has its own lock so Core Audio calls never
    // run under Gate, which the audio callback takes for every buffer.
    static readonly Lock EventGate = new();
    static readonly Lock ListenerGate = new();
    static bool systemListener;
    static uint aliveListenedDevice;
    /// <summary>The device the open queue was created on (the default at open time); 0 when unknown.</summary>
    internal static uint queueDevice;
    static long deviceEvents;
    static long reopens;
    static string? lastDeviceEvent;

    /// <summary>What a device event does to the output. Pure. A change of default output, or the device dying,
    /// while the queue is open closes it (it would keep feeding a stale or dead device until the idle close);
    /// with a clip loaded it reopens at once on the new default, from the last sample heard, after the wake
    /// silence. A device that comes alive again, or any event while closed, changes nothing: the next clip
    /// opens on whatever is the default then.</summary>
    public static string DeviceAction(string evt, bool deviceAlive, bool queueOpen, bool clipActive)
    {
        if (!queueOpen) return DeviceActionNone;
        if (evt == EventAliveChanged && deviceAlive) return DeviceActionNone;
        if (evt != EventDefaultChanged && evt != EventAliveChanged) return DeviceActionNone;
        return clipActive ? DeviceActionReopen : DeviceActionClose;
    }

    /// <summary>Listen for the default output changing (on the system object) and for the current default
    /// device dying (on that device), once each. Safe to call often; never makes a sound.</summary>
    public static void EnsureDeviceListeners()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try
        {
            lock (ListenerGate)
            {
                if (!systemListener)
                {
                    var address = new AudioObjectPropertyAddress { Selector = SelDefaultOutput, Scope = ScopeGlobal, Element = 0 };
                    int status = AudioObjectAddPropertyListener(1, &address, &OnDeviceProperty, null);
                    systemListener = status == 0;
                    if (status != 0) Daemon.Log($"audio: listening for default-output changes failed OSStatus {status}");
                }
                var device = DefaultDeviceId();
                if (device == 0 || device == aliveListenedDevice) return;
                var alive = new AudioObjectPropertyAddress { Selector = SelDeviceIsAlive, Scope = ScopeGlobal, Element = 0 };
                if (aliveListenedDevice != 0)
                    AudioObjectRemovePropertyListener(aliveListenedDevice, &alive, &OnDeviceProperty, null);
                int st = AudioObjectAddPropertyListener(device, &alive, &OnDeviceProperty, null);
                aliveListenedDevice = st == 0 ? device : 0;
                if (st != 0) Daemon.Log($"audio: listening for device {device} alive failed OSStatus {st}");
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            Daemon.Log($"audio: device listeners unavailable: {e.Message}");
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnDeviceProperty(uint objectId, uint count, AudioObjectPropertyAddress* addresses, void* user)
    {
        try
        {
            for (uint i = 0; i < count; i++)
            {
                var evt = addresses[i].Selector == SelDefaultOutput ? EventDefaultChanged
                    : addresses[i].Selector == SelDeviceIsAlive ? EventAliveChanged : null;
                if (evt is null) continue;
                var device = objectId;
                // Never act on Core Audio's notification thread: a synchronous queue stop from here can deadlock.
                // An escaped exception on a pool thread would end the daemon, so the work item catches everything.
                ThreadPool.UnsafeQueueUserWorkItem(static s =>
                {
                    try { HandleDeviceEvent(s.evt, s.device); }
                    catch (Exception e)
                    {
                        try { Daemon.Log($"audio: device event {s.evt} failed: {e}"); } catch { }
                    }
                }, (evt, device), preferLocal: false);
            }
        }
        catch (Exception e)
        {
            try { Daemon.Log($"audio: device listener failed: {e.Message}"); } catch { }
        }
        return 0;
    }

    /// <summary>Act on one device event (see <see cref="DeviceAction"/>) and log it. Public so a test can drive
    /// it with the queue closed, which makes no sound.</summary>
    public static string HandleDeviceEvent(string evt, uint device)
    {
        // One event at a time: a Bluetooth disconnect sends both events, and the second must see the first's reopen.
        lock (EventGate)
            return HandleDeviceEventSerial(evt, device);
    }

    static string HandleDeviceEventSerial(string evt, uint device)
    {
        bool alive = evt != EventAliveChanged || DeviceAlive(device);
        uint current = evt == EventDefaultChanged ? CurrentDefaultDevice() : 0;
        bool open, active, relevant;
        lock (Gate)
        {
            deviceEvents++;
            lastDeviceEvent = evt;
            open = queue != 0;
            active = clip != null;
            // Stale events change nothing: another device dying, or a "new" default the queue already plays on.
            relevant = queueDevice == 0 || (evt == EventAliveChanged ? device == queueDevice : current != queueDevice);
        }
        var action = DeviceAction(evt, alive, open && relevant, active);
        Daemon.Log($"audio: device event {evt} device={device} alive={alive} default={DefaultDeviceName() ?? "none"} open={open} clip={active} relevant={relevant} action={action}");
        if (action != DeviceActionNone)
            CloseQueue();

        // Decide the reopen only now, under the lock: a Play that landed while the stop ran loaded its clip
        // onto the closing queue and did not open one, so a clip with no queue is reopened here whatever the
        // action was, or its line would never finish. A Play that already reopened leaves nothing to do.
        bool reopen;
        lock (Gate)
        {
            reopen = clip != null && queue == 0 && !closing;
            if (reopen)
            {
                // Whatever sat in the dead queue's buffers was never heard: play it again from the last sample heard.
                readPos = playedPos;
                lastQueued = false;
                gen++;
                wakePending = true;
            }
        }
        if (reopen)
        {
            action = DeviceActionReopen;
            Action<long>? finished = null;
            long heard = 0;
            try
            {
                Open();
                lock (Gate) reopens++;
            }
            catch (InvalidOperationException e)
            {
                // No device to open on: finish the line with what was heard so the daemon is never stuck on it.
                lock (Gate)
                {
                    if (clip != null)
                    {
                        finished = onFinished;
                        heard = SamplesToMs(playedPos);
                        ClearClip();
                    }
                }
                Daemon.Log($"audio: reopen after {evt} failed, line finished at {heard} ms: {e.Message}");
                finished?.Invoke(heard);
            }
        }
        EnsureDeviceListeners();
        return action;
    }

    static uint DefaultDeviceId()
    {
        var address = new AudioObjectPropertyAddress { Selector = SelDefaultOutput, Scope = ScopeGlobal, Element = 0 };
        uint device = 0;
        uint size = sizeof(uint);
        return AudioObjectGetPropertyData(1, &address, 0, null, &size, &device) == 0 ? device : 0;
    }

    /// <summary>The default output device, or 0 when it cannot be read (not macOS, Core Audio missing).</summary>
    static uint CurrentDefaultDevice()
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        try { return DefaultDeviceId(); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    static bool DeviceAlive(uint device)
    {
        if (device == 0) return false;
        try
        {
            var address = new AudioObjectPropertyAddress { Selector = SelDeviceIsAlive, Scope = ScopeGlobal, Element = 0 };
            uint alive = 0;
            uint size = sizeof(uint);
            return AudioObjectGetPropertyData(device, &address, 0, null, &size, &alive) == 0 && alive != 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public static JsonObject Telemetry()
    {
        string? device = DefaultDeviceName();
        lock (Gate)
        {
            return new JsonObject
            {
                ["open"] = queue != 0,
                ["sink"] = queue == NullQueue || (queue == 0 && NullSinkRequested) ? "null" : "audioqueue",
                ["running"] = running,
                ["buffers"] = BufferCount,
                ["buffer_ms"] = BufferMs,
                ["sample_rate"] = Wav.SampleRate,
                ["underruns"] = underruns,
                ["callbacks"] = callbacks,
                ["max_callback_gap_ms"] = Math.Round(maxCallbackGapMs, 1),
                ["startup_ms"] = Math.Round(startupMs, 1),
                ["clip_active"] = clip != null,
                ["paused"] = clip != null && paused,
                ["position_ms"] = clip == null ? 0 : SamplesToMs(playedPos),
                ["duration_ms"] = clip == null ? 0 : SamplesToMs(clip.Length),
                ["idle_seconds"] = clip != null ? 0 : Math.Round(Stopwatch.GetElapsedTime(lastActiveTicks).TotalSeconds, 1),
                ["default_device"] = device,
                ["device_listener"] = systemListener,
                ["alive_listener_device"] = aliveListenedDevice,
                ["device_events"] = deviceEvents,
                ["last_device_event"] = lastDeviceEvent,
                ["reopens"] = reopens,
            };
        }
    }

    // ---- callback side (AudioQueue thread) ----

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnBuffer(void* user, nint aq, AudioQueueBuffer* buffer) => BufferDone(aq, buffer);

    /// <summary>A buffer came back from the output (the AudioQueue callback, or the null sink's clock): account
    /// for what it played, refill it and hand it back.</summary>
    static void BufferDone(nint aq, AudioQueueBuffer* buffer)
    {
        try
        {
            Action<long>? finished = null;
            long heard = 0;
            lock (Gate)
            {
                if (closing || aq != queue)
                    return;
                Interlocked.Increment(ref CallbackCount);
                callbacks++;
                long now = Stopwatch.GetTimestamp();
                double gapMs = 0;
                if (lastCallbackTicks == 0)
                {
                    startupMs = Stopwatch.GetElapsedTime(startTicks, now).TotalMilliseconds;
                }
                else
                {
                    gapMs = Stopwatch.GetElapsedTime(lastCallbackTicks, now).TotalMilliseconds;
                    if (gapMs > maxCallbackGapMs)
                        maxCallbackGapMs = gapMs;
                }
                lastCallbackTicks = now;

                int index = Array.IndexOf(buffers, (nint)buffer);
                if (index < 0)
                    return;

                // The buffer just came back: everything in it has played.
                if (clip != null && bufferGen[index] == gen)
                {
                    playedPos = bufferEnd[index];
                    if (bufferLast[index])
                    {
                        finished = onFinished;
                        heard = SamplesToMs(playedPos);
                        ClearClip();
                    }
                    else if (!paused && gapMs > BufferCount * BufferMs)
                    {
                        underruns++; // the whole queue ran dry mid-clip
                    }
                }

                Fill(index);
                if (aq != NullQueue)
                    AudioQueueEnqueueBuffer(aq, (nint)buffer, 0, null);
            }
            if (finished != null)
                ThreadPool.UnsafeQueueUserWorkItem(static s => s.cb(s.heard), (cb: finished, heard), preferLocal: false);
        }
        catch (Exception e)
        {
            try { Daemon.Log($"audio: callback failed: {e.Message}"); } catch { }
        }
    }

    /// <summary>Write the next 40 ms into buffer <paramref name="index"/> and tag it. Caller holds the lock.</summary>
    static void Fill(int index)
    {
        var buffer = (AudioQueueBuffer*)buffers[index];
        var dst = (short*)buffer->AudioData;
        int i = 0;

        while (tail != null && i < BufferSamples)
        {
            dst[i++] = tail[tailPos++];
            if (tailPos >= tail.Length)
                tail = null;
        }

        bool last = false;
        if (clip != null && !paused)
        {
            while (leadSilence > 0 && i < BufferSamples)
            {
                dst[i++] = 0;
                leadSilence--;
            }
            int n = Math.Min(BufferSamples - i, clip.Length - readPos);
            if (n > 0)
            {
                for (int k = 0; k < n; k++)
                {
                    int s = clip[readPos + k];
                    if (fadeIn > 0)
                    {
                        s = s * (FadeSamples - fadeIn) / FadeSamples;
                        fadeIn--;
                    }
                    dst[i + k] = (short)s;
                }
                readPos += n;
                i += n;
            }
            if (readPos >= clip.Length && !lastQueued)
            {
                lastQueued = true;
                last = true;
            }
        }

        if (i < BufferSamples)
            new Span<short>(dst + i, BufferSamples - i).Clear();
        buffer->AudioDataByteSize = BufferSamples * 2;
        bufferGen[index] = gen;
        bufferEnd[index] = readPos;
        bufferLast[index] = last;
    }

    // ---- helpers (caller holds the lock) ----

    /// <summary>Queue an 8 ms fade-out of what would have played next, so cutting the clip does not click.</summary>
    static int StartTail()
    {
        if (clip == null || paused || leadSilence > 0 || readPos >= clip.Length)
            return 0;
        int n = Math.Min(FadeSamples, clip.Length - readPos);
        var t = new short[n];
        for (int k = 0; k < n; k++)
            t[k] = (short)(clip[readPos + k] * (n - k) / (n + 1));
        tail = t;
        tailPos = 0;
        return n;
    }

    static void MoveTo(int to)
    {
        StartTail();
        gen++;
        readPos = to;
        playedPos = to;
        lastQueued = false;
        leadSilence = 0;
        fadeIn = FadeSamples;
        lastActiveTicks = Stopwatch.GetTimestamp();
    }

    static void ClearClip()
    {
        clip = null;
        onFinished = null;
        gen++;
        readPos = 0;
        playedPos = 0;
        lastQueued = false;
        paused = false;
        leadSilence = 0;
        fadeIn = 0;
        lastActiveTicks = Stopwatch.GetTimestamp();
    }

    static long SamplesToMs(long samples) => samples * 1000 / Wav.SampleRate;

    static void Fail(string call, int status)
    {
        string message = $"audio: {call} failed OSStatus {status}";
        Daemon.Log(message);
        throw new InvalidOperationException(message);
    }

    /// <summary>Name of the default output device, or null when CoreAudio cannot say.</summary>
    static string? DefaultDeviceName()
    {
        try
        {
            var address = new AudioObjectPropertyAddress { Selector = 0x644F7574, Scope = 0x676C6F62, Element = 0 }; // 'dOut', 'glob'
            uint device = 0;
            uint size = sizeof(uint);
            if (AudioObjectGetPropertyData(1, &address, 0, null, &size, &device) != 0 || device == 0)
                return null;

            address.Selector = 0x6C6E616D; // 'lnam'
            nint name = 0;
            size = (uint)sizeof(nint);
            if (AudioObjectGetPropertyData(device, &address, 0, null, &size, &name) != 0 || name == 0)
                return null;
            try
            {
                nint length = CFStringGetLength(name);
                var chars = new char[length];
                fixed (char* p = chars)
                    CFStringGetCharacters(name, new CFRange { Location = 0, Length = length }, p);
                return new string(chars);
            }
            finally
            {
                CFRelease(name);
            }
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- native ----

    [StructLayout(LayoutKind.Sequential)]
    struct AudioStreamBasicDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioQueueBuffer
    {
        public uint AudioDataBytesCapacity;
        public void* AudioData;
        public uint AudioDataByteSize;
        public void* UserData;
        public uint PacketDescriptionCapacity;
        public void* PacketDescriptions;
        public uint PacketDescriptionCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioObjectPropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CFRange
    {
        public nint Location;
        public nint Length;
    }

    [DllImport(AudioToolbox)]
    static extern int AudioQueueNewOutput(AudioStreamBasicDescription* format,
        delegate* unmanaged[Cdecl]<void*, nint, AudioQueueBuffer*, void> callback, void* userData,
        nint runLoop, nint runLoopMode, uint flags, nint* outQueue);

    [DllImport(AudioToolbox)]
    static extern int AudioQueueAllocateBuffer(nint queue, uint byteSize, nint* outBuffer);

    [DllImport(AudioToolbox)]
    static extern int AudioQueueEnqueueBuffer(nint queue, nint buffer, uint packetDescCount, void* packetDescs);

    [DllImport(AudioToolbox)]
    static extern int AudioQueueStart(nint queue, void* startTime);

    [DllImport(AudioToolbox)]
    static extern int AudioQueueStop(nint queue, byte immediate);

    [DllImport(AudioToolbox)]
    static extern int AudioQueueDispose(nint queue, byte immediate);

    [DllImport(CoreAudio)]
    static extern int AudioObjectGetPropertyData(uint objectId, AudioObjectPropertyAddress* address,
        uint qualifierSize, void* qualifier, uint* ioSize, void* data);

    [DllImport(CoreAudio)]
    static extern int AudioObjectAddPropertyListener(uint objectId, AudioObjectPropertyAddress* address,
        delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, void*, int> listener, void* clientData);

    [DllImport(CoreAudio)]
    static extern int AudioObjectRemovePropertyListener(uint objectId, AudioObjectPropertyAddress* address,
        delegate* unmanaged[Cdecl]<uint, uint, AudioObjectPropertyAddress*, void*, int> listener, void* clientData);

    [DllImport(CoreFoundation)]
    static extern nint CFStringGetLength(nint str);

    [DllImport(CoreFoundation)]
    static extern void CFStringGetCharacters(nint str, CFRange range, char* buffer);

    [DllImport(CoreFoundation)]
    static extern void CFRelease(nint obj);
}
