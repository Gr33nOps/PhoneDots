using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Concentus;
using Concentus.Enums;

namespace PhoneDots;

/// <summary>What the phone says about itself about twice a second.</summary>
public sealed record SpeakerReport(int WaitingMs, int DelayMs, int Gaps, int GapMs, int Patched, int Received, int Volume, int Output, int OutputMs, bool Awake, int LagMs, int NeedMs)
{
    /// <summary>Where the phone sends the sound, using Android's device numbers.</summary>
    public string OutputName => Output switch { 1 or 2 or 24 => "", 3 or 4 or 11 or 22 => "its headphones", 7 or 8 or 26 or 27 => "Bluetooth", _ => "" };

    /// <summary>Time between the PC playing something and the phone playing it.</summary>
    public int TotalMs => LagMs > 0 ? LagMs : WaitingMs + Math.Max(0, OutputMs) + 30;

    public static SpeakerReport? Parse(string line)
    {
        var parts = line.Split(' ');
        if (parts.Length != 13 || parts[0] != "s") return null;
        var n = new int[12];
        for (int i = 0; i < 12; i++) if (!int.TryParse(parts[i + 1], out n[i])) return null;
        return new(n[0], n[1], n[2], n[3], n[4], n[5], n[6], n[7], n[8], n[9] == 1, n[10], n[11]);
    }
}

/// <summary>Which half of the stereo sound a phone plays, so two phones can be a left and a right speaker.</summary>
public enum SpeakerPart { Both, Left, Right }

/// <summary>
/// Plays the PC's sound on one phone. A small program (phone\Speaker.java) is started there over adb; nothing is installed.
/// Over Wi-Fi the sound is compressed, encrypted and sent straight to the phone. Over USB it goes through adb untouched.
/// </summary>
public sealed class PhoneSpeaker : IDisposable
{
    private const int PieceFrames = 960; // 20 ms
    private const int PieceBytes = PieceFrames * 4;
    private const int Bitrate = 160_000;
    private const int QuietPieces = 100; // silence before sending pauses: 2 s
    private const int Kept = 256;
    private const int QueuedPieces = 150; // 3 s

    private readonly PhoneManager _phones;
    private readonly object _sending = new();
    private Process? _program;
    private TcpClient? _commands;
    private NetworkStream? _stream;
    private UdpClient? _direct;
    private AesGcm? _cipher;
    private AesGcm? _askCipher;
    private string? _forward;
    private volatile bool _stopped;
    private volatile bool _useDirect;
    private string? _programError;

    private readonly float[] _piece = new float[PieceFrames * 2];
    private long _heardAt; // when the PC heard the end of the piece being sent, microseconds
    private readonly System.Collections.Concurrent.BlockingCollection<(float[] sound, long heardAt, float peak)> _queue = new(QueuedPieces);
    private readonly byte[]?[] _sent = new byte[]?[Kept]; // for pieces the phone asks for again
    private readonly long[] _heard = new long[Kept];
    private int _pieces; // number of the next piece
    private uint _counter;
    private int _quietFor;
    private readonly IOpusEncoder _encoder;
    private readonly byte[] _encoded = new byte[1500];
    private readonly byte[] _plain = new byte[1500];
    private readonly byte[] _packet = new byte[1600];
    private readonly byte[] _raw = new byte[3 + 8 + PieceBytes];
    private readonly bool _forCalls;

    /// <summary>Raised once when the link ends without <see cref="Dispose"/>, with the reason.</summary>
    public event Action<string>? Failed;
    public event Action<SpeakerReport>? Reported;

    /// <summary>Gets the sound of the phone's apps, numbered pieces of 20 ms of Opus, once <see cref="HearCalls"/> is on.</summary>
    public volatile Action<int, byte[]>? CallSound;
    public event Action<string>? CallSoundFailed;

    public volatile SpeakerPart Part;
    public SpeakerReport? Latest { get; private set; }
    public bool IsDirect => _useDirect;

    /// <param name="forCalls">The sound becomes the phone's microphone instead of being played.</param>
    public PhoneSpeaker(PhoneManager phones, bool forCalls = false)
    {
        _forCalls = forCalls;
        _phones = phones;
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        _encoder = OpusCodecFactory.CreateEncoder(PcSound.SampleRate, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
        _encoder.Bitrate = Bitrate;
        _encoder.UseVBR = true;
        _encoder.UseConstrainedVBR = true;
        _encoder.Complexity = 5;
    }

    private static byte[] Player()
    {
        using var resource = typeof(PhoneSpeaker).Assembly.GetManifestResourceStream("speaker.jar")!;
        var bytes = new byte[resource.Length];
        resource.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Starts the phone's half and waits until it plays. Returns what went wrong, or null.</summary>
    /// <param name="sound">Where the PC's sound comes from. The phone joins it once it is ready.</param>
    internal async Task<string?> StartAsync(string target, int delayMs, IPieces sound)
    {
        if (_phones.AdbPath is not { } adb) return Tools.Missing;
        bool wireless = target.Contains(':');

        byte[] jar = Player();
        string remote = $"/data/local/tmp/phonedots-{Convert.ToHexString(SHA256.HashData(jar))[..10].ToLowerInvariant()}.jar";
        if (!(await _phones.RunAdbAsync($"-s {target} shell ls {remote}")).stdout.Contains(remote) || _stopped)
        {
            if (_stopped) return "Cancelled";
            string local = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            await File.WriteAllBytesAsync(local, jar);
            try
            {
                await _phones.RunAdbAsync($"-s {target} shell rm -f /data/local/tmp/phonedots-*.jar"); // earlier versions
                var push = await _phones.RunAdbAsync($"-s {target} push \"{local}\" {remote}", 20000);
                if (push.exitCode != 0) Log.Write($"Can't send the speaker program: {push.stderr.Trim()}");
                if (push.exitCode != 0) return "The phone didn't accept the speaker program. Reconnect it and try again";
            }
            finally { File.Delete(local); }
        }
        if (_stopped) return "Cancelled";

        string name = $"phonedots_{Random.Shared.NextInt64():x}";
        var start = new ProcessStartInfo(adb, $"-s {target} shell {(_forCalls ? "trap '' HUP; " : "")}CLASSPATH={remote} exec app_process / phonedots.Speaker {name} {(!wireless ? 50 : _forCalls ? 120 : 180)}{(_forCalls ? " calls" : "")}") // without HUP it outlives a lost connection
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        var process = Process.Start(start);
        if (process == null) return "adb didn't start";
        _program = process;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { waiting.TrySetResult(); End(_programError ?? "The phone's connection dropped"); };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == "waiting") waiting.TrySetResult();
            else if (e.Data?.StartsWith("hear ") == true) CallSoundFailed?.Invoke(e.Data[5..]);
            else if (e.Data?.StartsWith("error ") == true) { _programError = e.Data[6..]; Log.Write($"Speaker on the phone: {e.Data}"); }
        };
        process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) _programError ??= e.Data; };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (await Task.WhenAny(waiting.Task, Task.Delay(12000)) != waiting.Task || process.HasExited || _stopped)
            return _programError ?? "The phone didn't answer";

        var (code, port, error) = await _phones.RunAdbAsync($"-s {target} forward tcp:0 localabstract:{name}");
        if (code != 0 || !int.TryParse(port.Trim(), out int local1)) return $"No route to the phone: {error.Trim()}";
        _forward = $"-s {target} forward --remove tcp:{local1}";

        _commands = new TcpClient { NoDelay = true, SendBufferSize = 1 << 16 };
        await _commands.ConnectAsync(IPAddress.Loopback, local1);
        _stream = _commands.GetStream();
        _stream.WriteTimeout = 4000;
        SetDelay(delayMs);

        var ready = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => ReadReports(ready));
        byte[] key = RandomNumberGenerator.GetBytes(16);
        if (wireless)
        {
            Command(4, key);
            if (await Task.WhenAny(ready.Task, Task.Delay(4000)) == ready.Task && ready.Task.Result > 0)
            {
                _cipher = new AesGcm(key, 16);
                _askCipher = new AesGcm(key, 16);
                _direct = new UdpClient(AddressFamily.InterNetwork);
                if (OperatingSystem.IsWindows()) _direct.Client.IOControl(-1744830452, new byte[4], null); // a refused packet must not end the socket (SIO_UDP_CONNRESET)
                _direct.Connect(target[..target.LastIndexOf(':')], ready.Task.Result);
                _useDirect = true;
                _ = Task.Run(AnswerRequests);
            }
        }
        if (_stopped) return "Cancelled";
        new Thread(SendQueued) { IsBackground = true, Name = "Phone speaker", Priority = ThreadPriority.AboveNormal }.Start();
        _ = Task.Run(CompareClocks);
        sound.Add(this);

        // The first pieces are sent even when the PC is silent, so this also proves the route works
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 8000)
        {
            await Task.Delay(100);
            if (_stopped) return _programError ?? "Cancelled";
            if (Latest is { Received: > 0 }) return null;
            if (_useDirect && deadline.ElapsedMilliseconds > 3000)
            {
                Log.Write("Nothing gets straight to the phone, using adb for the sound");
                _useDirect = false; // some routers keep devices apart
            }
        }
        return "No sound reached the phone";
    }

    private void ReadReports(TaskCompletionSource<int> port)
    {
        try
        {
            using var reader = new StreamReader(_stream!);
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith("c ")) ClockAnswer(line);
                else if (line.StartsWith("a "))
                {
                    var parts = line.Split(' ');
                    CallSound?.Invoke(int.Parse(parts[1]), Convert.FromBase64String(parts[2]));
                }
                else if (line.StartsWith("u ")) port.TrySetResult(int.Parse(line[2..]));
                else if (SpeakerReport.Parse(line) is { } report)
                {
                    Latest = report;
                    Reported?.Invoke(report);
                }
            }
        }
        catch (Exception) { }
        End(_programError ?? "The phone's connection dropped");
    }

    private void Command(byte type, ReadOnlySpan<byte> data)
    {
        var message = new byte[3 + data.Length];
        message[0] = type;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(1), (ushort)data.Length);
        data.CopyTo(message.AsSpan(3));
        Write(message);
    }

    private void Write(ReadOnlySpan<byte> message)
    {
        try { lock (_sending) _stream?.Write(message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { End("The phone's connection dropped"); }
    }

    public void SetVolume(int percent) => Command(1, new[] { (byte)Math.Clamp(percent, 0, 100) });

    /// <summary>Whether the sound of the phone's apps comes here instead of out of the phone.</summary>
    public void HearCalls(bool on) => Command(7, new[] { on ? (byte)1 : (byte)0 });

    /// <summary>Lets the phone have its microphone back at once. After a lost connection it waits a moment for the PC to return.</summary>
    public void Goodbye() => Command(8, default);

    public void SetDelay(int ms)
    {
        Span<byte> value = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(value, (ushort)ms);
        Command(2, value);
    }

    // ---- The two clocks, so that several phones can play at the same moment ----

    private readonly Queue<(long trip, long ahead, long at)> _clock = new();
    private volatile int _togetherMs;

    /// <summary>
    /// How long after the PC this phone should be heard. Every phone gets the same number and works out
    /// the moment itself. 0 while only one phone plays, which then keeps its delay as short as it can.
    /// </summary>
    public int TogetherMs
    {
        get => _togetherMs;
        set
        {
            if (_togetherMs == value) return;
            _togetherMs = value;
            SendClock();
        }
    }

    private async Task CompareClocks()
    {
        var question = new byte[8];
        for (int i = 0; !_stopped; i++)
        {
            if (_useDirect) AskClockDirectly(); // much quicker than adb, so more exact
            else
            {
                BinaryPrimitives.WriteInt64BigEndian(question, SpeakerHub.Now);
                Command(5, question);
            }
            await Task.Delay(i < 20 ? 60 : 500);
        }
    }

    private void ClockAnswer(string line)
    {
        long now = SpeakerHub.Now;
        var parts = line.Split(' ');
        if (parts.Length == 3 && long.TryParse(parts[1], out long asked) && long.TryParse(parts[2], out long phone)) ClockAnswer(asked, phone, now);
    }

    private void ClockAnswer(long asked, long phone, long now)
    {
        lock (_clock)
        {
            _clock.Enqueue((now - asked, phone - (asked + now) / 2, now));
            while (_clock.Count > 300) _clock.Dequeue();
            if (_clock.Count < 4) return;
        }
        SendClock();
    }

    private void SendClock()
    {
        var data = new byte[10];
        lock (_clock)
        {
            if (_clock.Count == 0) return; // sent with the first answer
            // The quickest question and answer had the least chance of being held up in one direction.
            // Old ones slowly lose their worth, because the clocks drift apart by up to 50 microseconds a second.
            long now = SpeakerHub.Now;
            BinaryPrimitives.WriteInt64BigEndian(data, _clock.MinBy(c => c.trip + (now - c.at) / 20_000).ahead);
        }
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(8), (ushort)_togetherMs);
        Command(6, data);
    }

    // ---- Sending ----

    /// <summary>Takes a copy of 20 ms of stereo. Never waits, so a phone that hangs can't hold up the others.</summary>
    internal void Offer(float[] piece, long heardAt, float peak)
    {
        if (_stopped) return;
        var copy = System.Buffers.ArrayPool<float>.Shared.Rent(piece.Length);
        piece.CopyTo(copy, 0);
        if (!_queue.TryAdd((copy, heardAt, peak))) System.Buffers.ArrayPool<float>.Shared.Return(copy);
    }

    private void SendQueued()
    {
        while (!_stopped)
        {
            if (!_queue.TryTake(out var next, 200)) continue;
            next.sound.AsSpan(0, _piece.Length).CopyTo(_piece);
            System.Buffers.ArrayPool<float>.Shared.Return(next.sound);
            _heardAt = next.heardAt;
            try { SendPiece(next.peak); }
            catch (Exception ex) when (!_stopped)
            {
                Log.Write($"Sending to the phone: {ex}");
                End("Sending sound to the phone failed");
            }
            catch (Exception) { }
        }
    }

    private void SendPiece(float peak)
    {
        int only = Part switch { SpeakerPart.Left => 0, SpeakerPart.Right => 1, _ => -1 };
        if (only >= 0) for (int i = 0; i < _piece.Length; i += 2) _piece[i] = _piece[i + 1] = _piece[i + only];

        _quietFor = peak < 0.00002f ? _quietFor + 1 : 0;
        if (_quietFor > QuietPieces && Latest is { Received: > 0 }) // until then it is still proving the route
        {
            if (_quietFor % 50 != 1) return; // told again now and then
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, _pieces);
            Command(3, number);
            return;
        }

        if (_useDirect || _direct != null && _pieces == 0) SendDirect();
        else SendThroughAdb();
    }

    private void SendThroughAdb()
    {
        _raw[0] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(_raw.AsSpan(1), 8 + PieceBytes);
        BinaryPrimitives.WriteInt64BigEndian(_raw.AsSpan(3), _heardAt);
        for (int i = 0; i < _piece.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(_raw.AsSpan(11 + i * 2), (short)Math.Round(_piece[i] * 32767));
        _pieces++;
        Write(_raw);
    }

    private void SendDirect()
    {
        int length = _encoder.Encode(_piece, PieceFrames, _encoded, _encoded.Length);
        int number = _pieces++;
        lock (_sent)
        {
            _sent[number % Kept] = _encoded.AsSpan(0, length).ToArray();
            _heard[number % Kept] = _heardAt;
        }
        // Each packet also repeats the one before, so a single lost packet is never heard
        SendPieces(Math.Max(0, number - 1), number);
    }

    private void SendPieces(int first, int last)
    {
        lock (_sent)
        {
            BinaryPrimitives.WriteInt32BigEndian(_plain, first);
            _plain[4] = (byte)(last - first + 1);
            BinaryPrimitives.WriteInt64BigEndian(_plain.AsSpan(5), _heard[last % Kept]);
            int length = 13;
            for (int n = first; n <= last; n++)
            {
                if (_sent[n % Kept] is not { } piece || length + 2 + piece.Length > 1400) return;
                BinaryPrimitives.WriteInt16BigEndian(_plain.AsSpan(length), (short)piece.Length);
                piece.CopyTo(_plain, length + 2);
                length += 2 + piece.Length;
            }

            SendPacket(length);
        }
    }

    private void AskClockDirectly()
    {
        lock (_sent)
        {
            BinaryPrimitives.WriteInt32BigEndian(_plain, -1);
            _plain[4] = 0; // no pieces
            BinaryPrimitives.WriteInt64BigEndian(_plain.AsSpan(5), SpeakerHub.Now);
            SendPacket(13);
        }
    }

    /// <summary>Encrypts and sends what is in <see cref="_plain"/>. The caller holds the lock.</summary>
    private void SendPacket(int length)
    {
        Span<byte> nonce = stackalloc byte[12];
        nonce.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(nonce[8..], ++_counter);
        BinaryPrimitives.WriteUInt32BigEndian(_packet, _counter);
        try
        {
            _cipher!.Encrypt(nonce, _plain.AsSpan(0, length), _packet.AsSpan(4, length), _packet.AsSpan(4 + length, 16));
            _direct!.Client.Send(_packet, 0, length + 20, SocketFlags.None);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { } // a pause in the network; the pieces are asked for again
    }

    /// <summary>The phone names the pieces it is missing, and they are sent once more.</summary>
    private async Task AnswerRequests()
    {
        var plain = new byte[1600];
        var nonce = new byte[12];
        while (!_stopped)
        {
            try
            {
                byte[] message = (await _direct!.ReceiveAsync()).Buffer;
                long now = SpeakerHub.Now;
                int length = message.Length - 20;
                if (length is < 4 or > 1500) continue;
                message.AsSpan(0, 4).CopyTo(nonce.AsSpan(8));
                _askCipher!.Decrypt(nonce, message.AsSpan(4, length), message.AsSpan(4 + length, 16), plain.AsSpan(0, length));
                if (length == 20 && BinaryPrimitives.ReadInt32BigEndian(plain) == -1)
                {
                    ClockAnswer(BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(4)), BinaryPrimitives.ReadInt64BigEndian(plain.AsSpan(12)), now);
                    continue;
                }
                if (length > 9 && BinaryPrimitives.ReadInt32BigEndian(plain) == -2)
                {
                    int first = BinaryPrimitives.ReadInt32BigEndian(plain.AsSpan(4));
                    for (int n = 0, at = 9; n < plain[8]; n++)
                    {
                        int size = BinaryPrimitives.ReadInt16BigEndian(plain.AsSpan(at));
                        CallSound?.Invoke(first + n, plain.AsSpan(at + 2, size).ToArray());
                        at += 2 + size;
                    }
                    continue;
                }
                for (int i = 0; i < length; i += 4)
                {
                    int number = BinaryPrimitives.ReadInt32BigEndian(plain.AsSpan(i));
                    if (number >= 0 && number < _pieces && number > _pieces - Kept + 8) SendPieces(number, number);
                }
            }
            catch (CryptographicException) { } // not from the phone
            catch (SocketException) { await Task.Delay(20); }
            catch (ObjectDisposedException) { return; }
        }
    }

    private int _ended;

    private void End(string reason)
    {
        if (_stopped || Interlocked.Exchange(ref _ended, 1) == 1) return;
        _stopped = true;
        Task.Run(() => Failed?.Invoke(reason)); // may be on a thread that the listener will want to stop
    }

    public void Dispose()
    {
        _stopped = true;
        _ended = 1;
        try { _commands?.Dispose(); } catch { } // the phone's program ends when this closes
        _direct?.Dispose();
        if (_program is { } program)
        {
            try { if (!program.WaitForExit(600)) program.Kill(true); } catch { }
            program.Dispose();
        }
        if (_forward is { } forward) _ = _phones.RunAdbAsync(forward);
        lock (_sent)
        {
            _cipher?.Dispose();
            _askCipher?.Dispose();
        }
    }
}
