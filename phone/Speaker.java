package phonedots;

import android.media.AudioAttributes;
import android.media.AudioDeviceInfo;
import android.media.AudioFormat;
import android.media.AudioTimestamp;
import android.media.AudioTrack;
import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.IBinder;
import android.os.Looper;
import android.os.Process;

import io.github.jaredmdobson.concentus.OpusDecoder;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.lang.reflect.Method;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.SocketAddress;
import java.nio.ByteBuffer;

import javax.crypto.Cipher;
import javax.crypto.spec.GCMParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Plays the PC's sound on the phone. It is started over adb with app_process, so nothing is installed,
 * and it ends as soon as the PC closes the connection.
 *
 * The adb connection carries commands: one byte type, two bytes length (big endian), then the data.
 *   0 = eight bytes: when the PC heard the end of it (its clock, microseconds), then sound (48 kHz, 16 bit, stereo), used over USB
 *   1 = phone volume (one byte, 0..100)
 *   2 = delay in ms (two bytes, 0 = automatic)
 *   3 = the PC went quiet after this many pieces (four bytes)
 *   4 = open the direct route: 16 byte key. The answer is "u port"
 *   5 = what time is it (the PC's clock, eight bytes). The answer is "c" with that and this phone's clock
 *   6 = this phone's clock minus the PC's (eight bytes), then how many ms after the PC every phone should be
 *       heard (two bytes, 0 = this phone is alone and chooses for itself)
 *   7 = send the sound of this phone's apps to the PC (one byte, 0 or 1), see Calls
 *   8 = the PC is done, as opposed to a lost connection
 * Started with "calls" as the third word, the sound becomes the phone's microphone instead of being played.
 * Over Wi-Fi the sound comes straight to that port instead, because adb waits for a reply to every
 * piece it sends and falls seconds behind on a busy network. Each packet: a four byte counter, then
 * encrypted (AES-GCM): number of the first piece, how many, when the PC heard the end of the last one, and for each its length and Opus data (20 ms).
 * Missing pieces are asked for again on the same port. A packet without pieces asks for the time, like command 5.
 * The answer is -1, that time and this phone's clock.
 * Sound for the PC goes the same two ways: a packet with -2, the number of the first piece, how many, and for each its
 * length and Opus data, or over adb a line "a number base64".
 * To the PC, on the adb connection: one line of text about twice a second, see report().
 */
public final class Speaker {
    private static final int RATE = 48000, BLOCK = 480, PIECE = 960;
    private static final int SIZE = 1 << 17, MASK = SIZE - 1; // frames, 2.7 s
    private static final int SLOTS = 256; // pieces, 5 s
    private static final int LONGEST_MS = 700;

    // Sound ready to play. Only the player moves "ready" on the direct route, only the receiver over USB.
    private static final short[] ring = new short[SIZE * 2];
    private static volatile long ready;

    // Pieces as they arrived on the direct route
    private static final byte[][] pieces = new byte[SLOTS][];
    private static final int[] numbers = new int[SLOTS];
    private static volatile int newest = -1; // highest piece number so far
    private static int next;                 // piece the player decodes next
    private static OpusDecoder decoder;
    private static final short[] decoded = new short[PIECE * 2];
    private static volatile boolean direct;

    private static volatile int received, silentAfter = -1;
    private static volatile long waitingNow;
    private static volatile int targetMs;
    private static volatile boolean automatic = true, closed;
    private static int startMs;
    private static volatile int gaps, gapMs, patched, outputMs = -1;
    private static volatile int enoughMs = LONGEST_MS; // delay this connection has needed lately
    // The newest sound that arrived: its piece number (or the frame count after it, over USB) and when the PC heard it
    private static volatile long[] mark;
    private static volatile boolean clockKnown;
    private static volatile long clockAhead; // microseconds this phone's clock is ahead of the PC's
    private static volatile int togetherMs;  // when several phones play: how long after the PC they are all heard
    private static volatile int lagMs = -1, needMs = -1;
    private static volatile AudioTrack track;
    private static final Object more = new Object();
    private static boolean calls;      // be the phone's microphone
    private static volatile boolean goodbye;
    private static volatile SocketAddress pcAddress;
    private static DatagramSocket directSocket;
    private static SecretKeySpec directKey;

    public static void main(String[] args) {
        try {
            String name = args[0];
            startMs = targetMs = Integer.parseInt(args[1]);
            calls = args.length > 2 && args[2].equals("calls");
            Looper.prepareMainLooper(); // AudioTrack posts its events to a looper
            if (calls) Calls.begin();
            LocalServerSocket server = new LocalServerSocket(name);
            System.out.println("waiting");
            // Without a PC nothing would ever end this program
            Thread guard = new Thread(() -> {
                try { Thread.sleep(15000); } catch (InterruptedException e) { return; }
                System.exit(2);
            });
            guard.start();
            LocalSocket socket = server.accept();
            guard.interrupt();
            server.close();
            run(socket);
        } catch (Throwable e) {
            System.out.println("error " + (calls ? Calls.cause(e) : e));
            e.printStackTrace(System.out);
        }
        System.exit(0);
    }

    private static void run(LocalSocket socket) throws Exception {
        track = calls ? Calls.track() : open(false);

        OutputStream out = socket.getOutputStream();
        Thread reporter = new Thread(() -> {
            try {
                while (!closed) {
                    byte[] line = report().getBytes("UTF-8");
                    synchronized (out) {
                        out.write(line);
                        out.flush();
                    }
                    Thread.sleep(400);
                }
            } catch (Throwable e) {
                closed = true;
            }
        });
        Thread player = new Thread(() -> {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
            try {
                play();
            } catch (Throwable e) {
                System.out.println("error " + e);
                closed = true;
            }
        });
        reporter.start();
        player.start();
        try {
            receive(new DataInputStream(new BufferedInputStream(socket.getInputStream(), 16384)), out);
        } catch (IOException e) {
            // the PC has gone
        }
        closed = true;
        synchronized (more) { more.notifyAll(); }
        if (calls) Calls.hear(false, null);
        player.join(500);
        if (calls && !goodbye) Calls.hold(track, 15000);
        track.pause();
        track.flush();
        track.release();
    }

    /**
     * The quick way through Android is about 130 ms shorter, but on some phones it slips now and then by 5 to 20 ms.
     * Nobody hears that on one phone. Several phones would fall out of step, so then the steady way is used.
     */
    private static AudioTrack open(boolean steady) {
        int smallest = AudioTrack.getMinBufferSize(RATE, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack opened = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder()
                        .setUsage(AudioAttributes.USAGE_MEDIA)
                        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
                .setAudioFormat(new AudioFormat.Builder().setSampleRate(RATE)
                        .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
                .setBufferSizeInBytes(Math.max(smallest, BLOCK * 4 * 12))
                .setPerformanceMode(steady ? AudioTrack.PERFORMANCE_MODE_POWER_SAVING : AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
                .build();
        opened.setBufferSizeInFrames(Math.max(smallest / 4, BLOCK * 4)); // the rest is room to grow
        return opened;
    }

    private static void receive(DataInputStream in, OutputStream out) throws Exception {
        byte[] data = new byte[65536];
        while (!closed) {
            int type = in.readUnsignedByte(), length = in.readUnsignedShort();
            in.readFully(data, 0, length);
            switch (type) {
                case 0:
                    int frames = (length - 8) / 4;
                    long at = ready;
                    for (int i = 0; i < frames * 2; i++)
                        ring[(int) ((at * 2 + i) & (SIZE * 2 - 1))] = (short) ((data[8 + i * 2] & 255) | (data[9 + i * 2] << 8));
                    ready = at + frames;
                    if (!direct || newest < 1) {
                        direct = false; // the PC gave up on the direct route
                        mark = new long[]{ready, ByteBuffer.wrap(data).getLong()};
                    }
                    arrived(received + 1);
                    break;
                case 1:
                    setVolume(data[0]);
                    break;
                case 2:
                    int wanted = (data[0] & 255) << 8 | (data[1] & 255);
                    automatic = wanted == 0;
                    targetMs = automatic ? startMs : wanted;
                    break;
                case 3:
                    for (int i = 0; i < 3; i++) { earliest[i] = Long.MAX_VALUE; latest[i] = 0; }
                    silentAfter = ByteBuffer.wrap(data).getInt();
                    break;
                case 4:
                    openDirect(new SecretKeySpec(data, 0, 16, "AES"), out);
                    break;
                case 5:
                    byte[] answer = ("c " + ByteBuffer.wrap(data).getLong() + " " + System.nanoTime() / 1000 + "\n").getBytes("UTF-8");
                    synchronized (out) {
                        out.write(answer);
                        out.flush();
                    }
                    break;
                case 6:
                    clockAhead = ByteBuffer.wrap(data).getLong();
                    togetherMs = (data[8] & 255) << 8 | (data[9] & 255);
                    clockKnown = true;
                    break;
                case 7:
                    if (calls) Calls.hear(data[0] != 0, (number, piece) -> sendHeard(number, piece, out));
                    break;
                case 8:
                    goodbye = true;
                    return;
                default:
            }
        }
    }

    private static byte[] before; // the piece sent last, which goes along once more
    private static Cipher heardCipher;

    /** On its own thread. The counters start at 0xC0000000, far from those of the other answers. */
    private static void sendHeard(int number, byte[] piece, OutputStream out) throws Exception {
        SocketAddress pc = pcAddress;
        if (!direct || pc == null) {
            byte[] line = ("a " + number + " " + android.util.Base64.encodeToString(piece, android.util.Base64.NO_WRAP) + "\n").getBytes("UTF-8");
            synchronized (out) {
                out.write(line);
                out.flush();
            }
            return;
        }
        if (heardCipher == null) heardCipher = Cipher.getInstance("AES/GCM/NoPadding");
        boolean both = number > 0 && before != null && before.length + piece.length < 1300;
        ByteBuffer body = ByteBuffer.allocate(1500).putInt(-2).putInt(both ? number - 1 : number).put((byte) (both ? 2 : 1));
        if (both) body.putShort((short) before.length).put(before);
        body.putShort((short) piece.length).put(piece);
        before = piece;
        tell(directSocket, pc, heardCipher, directKey, 0xC0000000 + heardPackets++, body.array(), body.position());
    }

    private static int heardPackets;

    private static void arrived(int count) {
        received = count;
        synchronized (more) { more.notifyAll(); }
    }

    /** The PC stopped sending on purpose because nothing is playing, so running out is not a fault. */
    private static boolean quiet() { return received == silentAfter; }

    private static void openDirect(SecretKeySpec key, OutputStream out) throws Exception {
        decoder = new OpusDecoder(RATE, 2);
        java.util.Arrays.fill(numbers, -1);
        direct = true;
        DatagramSocket socket = new DatagramSocket(0);
        socket.setReceiveBufferSize(1 << 18);
        directSocket = socket;
        directKey = key;
        Thread thread = new Thread(() -> {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
            try {
                listen(socket, key);
            } catch (Throwable e) {
                System.out.println("error " + e);
                closed = true;
            }
        });
        thread.setDaemon(true);
        thread.start();
        synchronized (out) {
            out.write(("u " + socket.getLocalPort() + "\n").getBytes("UTF-8"));
            out.flush();
        }
    }

    private static byte[] nonce(int counter) {
        return ByteBuffer.allocate(12).putInt(8, counter).array(); // the key is new for every connection
    }

    private static void listen(DatagramSocket socket, SecretKeySpec key) throws Exception {
        Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
        byte[] raw = new byte[2048], plain = new byte[2048];
        DatagramPacket packet = new DatagramPacket(raw, raw.length);
        SocketAddress pc = null;
        long lastAsked = 0;
        int asked = 0x80000000; // counters from the phone have the top bit set, so no counter is used twice
        while (!closed) {
            packet.setLength(raw.length);
            socket.receive(packet);
            int length;
            try {
                cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(128, nonce(ByteBuffer.wrap(raw).getInt())));
                length = cipher.doFinal(raw, 4, packet.getLength() - 4, plain, 0);
            } catch (Exception e) {
                continue; // not from the PC
            }
            pc = pcAddress = packet.getSocketAddress();
            ByteBuffer body = ByteBuffer.wrap(plain, 0, length);
            int first = body.getInt(), count = body.get();
            long heard = body.getLong();
            if (count == 0) {
                long clock = System.nanoTime() / 1000;
                tell(socket, pc, cipher, key, ++asked, ByteBuffer.allocate(20).putInt(-1).putLong(heard).putLong(clock).array(), 20);
                continue;
            }
            for (int n = first; n < first + count; n++) {
                byte[] piece = new byte[body.getShort()];
                body.get(piece);
                synchronized (pieces) {
                    if (numbers[n % SLOTS] >= n) continue;
                    pieces[n % SLOTS] = piece;
                    numbers[n % SLOTS] = n;
                }
                if (n > newest) {
                    newest = n;
                    if (n == first + count - 1) mark = new long[]{n, heard};
                }
            }
            arrived(newest + 1);

            long now = System.nanoTime();
            if (count > 1 || newest == 0) timeliness(now / 1_000_000 - newest * 20L);
            if (now - lastAsked < 25_000_000L) continue;
            ByteBuffer list = ByteBuffer.allocate(4 * 24);
            synchronized (pieces) {
                for (int n = Math.max(next, newest - 60); n < newest && list.hasRemaining(); n++)
                    if (numbers[n % SLOTS] != n) list.putInt(n);
            }
            if (list.position() == 0) continue;
            lastAsked = now;
            tell(socket, pc, cipher, key, ++asked, list.array(), list.position());
        }
    }

    private static void tell(DatagramSocket socket, SocketAddress pc, Cipher cipher, SecretKeySpec key, int counter, byte[] text, int length) throws Exception {
        cipher.init(Cipher.ENCRYPT_MODE, key, new GCMParameterSpec(128, nonce(counter)));
        byte[] secret = cipher.doFinal(text, 0, length);
        byte[] message = ByteBuffer.allocate(4 + secret.length).putInt(counter).put(secret).array();
        try {
            socket.send(new DatagramPacket(message, message.length, pc));
        } catch (IOException e) {
            // a pause in the network; the PC asks again, and so does this phone
        }
    }

    // Earliest and latest arrival, compared with perfectly even ones, in each of the last three 8 second stretches
    private static final long[] earliest = {Long.MAX_VALUE, Long.MAX_VALUE, Long.MAX_VALUE}, latest = new long[3];
    private static int stretch, inStretch;

    private static void timeliness(long offset) {
        earliest[stretch] = Math.min(earliest[stretch], offset);
        latest[stretch] = Math.max(latest[stretch], offset);
        if (++inStretch < 400) return;
        inStretch = 0;
        long first = Math.min(earliest[0], Math.min(earliest[1], earliest[2]));
        long last = Math.max(latest[0], Math.max(latest[1], latest[2]));
        enoughMs = (int) Math.max(60, Math.min(LONGEST_MS, last - first + 45));
        stretch = (stretch + 1) % 3;
        earliest[stretch] = Long.MAX_VALUE;
        latest[stretch] = 0;
    }

    /** Frames that arrived and have not been played. */
    private static long waiting(double position) {
        return ready - (long) position + (direct ? Math.max(0, newest + 1 - next) * (long) PIECE : 0);
    }

    /** Microseconds between the PC hearing the sound at this position and now, on the PC's clock. */
    private static double age(double position) {
        long[] newestSound = mark;
        double after = direct ? ready - position + (newestSound[0] + 1 - next) * (double) PIECE : newestSound[0] - position;
        return System.nanoTime() / 1000 - clockAhead - newestSound[1] + after * 1e6 / RATE;
    }

    /** Decodes pieces until there is enough for the next block. False when there is nothing left. */
    private static boolean prepare(double position) throws Exception {
        while (ready - (long) position < BLOCK + 8) {
            if (!direct || next > newest) return false;
            byte[] piece = null;
            synchronized (pieces) {
                if (numbers[next % SLOTS] == next) piece = pieces[next % SLOTS];
                next++;
            }
            if (piece == null) {
                patched++; // Opus fills in a short stretch that sounds like what came before
                decoder.decode(null, 0, 0, decoded, 0, PIECE, false);
            } else {
                decoder.decode(piece, 0, piece.length, decoded, 0, PIECE, false);
            }
            for (int i = 0; i < PIECE * 2; i++) ring[(int) ((ready * 2 + i) & (SIZE * 2 - 1))] = decoded[i];
            ready += PIECE;
        }
        return true;
    }

    /** Skips ahead so that exactly the wanted delay is left. */
    private static double skipTo(double position, int target) {
        long extra = waiting(position) - target;
        if (extra <= 0) return position;
        if (!direct) return position + extra;
        long inRing = ready - (long) position;
        if (extra <= inRing) return position + extra;
        next += (int) ((extra - inRing) / PIECE);
        return ready;
    }

    /** Pulls sound out of the ring at very slightly more or less than normal speed, so the two clocks never drift apart. */
    private static void play() throws Exception {
        short[] block = new short[BLOCK * 2];
        double position = 0;       // frame to play next, with its fraction
        double level = 0;          // smoothed frames waiting
        boolean playing = false;
        float gain = 0;            // short fades hide the edges of a gap
        long lastGap = System.nanoTime();
        int silentBlocks = 0, blocks = 0, dry = 0;
        long sent = 0;
        AudioTimestamp stamp = new AudioTimestamp();
        boolean stamped = false;
        double late = 0, travel = -1; // smoothed: microseconds too late compared with the other phones, and on the way here
        boolean wasTogether = false, steady = false;
        long aloneSince = 0, resumed = System.nanoTime() - 2_000_000_000L;
        track.play();

        while (!closed) {
            int target = targetMs * RATE / 1000;
            long waiting = waiting(position);
            waitingNow = waiting;

            // Several phones: be heard at the agreed moment. Alone: keep the wanted amount waiting.
            boolean timed = clockKnown && mark != null;
            boolean together = timed && togetherMs > 0;
            if (together) aloneSince = 0;
            else if (steady && aloneSince == 0) aloneSince = System.nanoTime();
            // Back to the quick way only after half a minute, because the other phone may just be reconnecting
            if (calls) { /* there is only one way */ } else if (steady ? aloneSince != 0 && System.nanoTime() - aloneSince > 30_000_000_000L : together) {
                AudioTrack old = track;
                steady = !steady;
                track = open(steady);
                old.pause();
                old.flush();
                old.release();
                track.play();
                sent = 0;
                blocks = dry = 0;
                outputMs = -1;
                stamped = playing = false;
                gain = 0;
            }
            boolean settled = blocks > (stamped ? 50 : 200); // the way through Android has been measured
            double inside = outputMs >= 0 ? outputMs * 1000.0 : 50000; // microseconds in Android's own output
            if (stamped) inside = (sent - stamp.framePosition) * 1e6 / RATE - (System.nanoTime() - stamp.nanoTime) / 1000.0;
            double lag = timed ? age(position) + inside : 0;
            if (timed && waiting > 0) {
                double way = lag - inside - waiting * 1e6 / RATE;
                if (!quiet()) travel = travel < 0 ? way : travel + (way - travel) * 0.01;
                if (settled) needMs = (int) ((target * 1e6 / RATE + inside + travel) / 1000);
                if (playing) lagMs = (int) (lag / 1000);
            }
            double tooLate = lag - togetherMs * 1000.0;
            if (together != wasTogether) {
                wasTogether = together;
                late = tooLate;
                level = waiting;
            }

            if (!playing && together) {
                if (settled && waiting >= BLOCK * 2 && tooLate >= 0) {
                    position = skipTo(position, (int) Math.max(BLOCK * 2, waiting - tooLate * RATE / 1e6));
                    late = 0;
                    level = target;
                    playing = true;
                    silentBlocks = 0;
                }
            } else if (playing && together) {
                late += (tooLate - late) * 0.03;
                if (Math.abs(late) > 25000 && !quiet()) {
                    // Too far off to glide there
                    if (late > 0) position = skipTo(position, (int) Math.max(BLOCK * 2, waiting - late * RATE / 1e6));
                    else position = Math.max(Math.max(0, ready - SIZE + 4 * BLOCK), position + late * RATE / 1e6);
                    late = 0;
                    gain = 0;
                }
            }

            if (together && playing) {
                // handled above
            } else if (!playing) {
                if (!together && waiting >= target) {
                    position = skipTo(position, target);
                    level = target;
                    playing = true;
                    silentBlocks = 0;
                } else if (++silentBlocks > 200 && quiet() && !calls) { // an app that records must keep getting silence
                    // Nothing for two seconds: let the phone's audio hardware sleep
                    track.pause();
                    track.flush();
                    synchronized (more) {
                        while (quiet() && !closed) try { more.wait(); } catch (InterruptedException e) { return; }
                    }
                    silentBlocks = 0;
                    sent = 0; // flushing starts the count again
                    stamped = false;
                    track.play();
                    continue;
                }
            } else if (waiting > target + RATE / 5 && waiting > target * 2) {
                position = skipTo(position, target); // a burst after a hold-up: drop what is too late
                level = target;
                gain = 0;
            }

            if (playing && !prepare(position)) {
                playing = false;
                if (!quiet() && System.nanoTime() - resumed > 1_500_000_000L) {
                    gaps++;
                    lastGap = System.nanoTime();
                    if (automatic) targetMs = Math.min(LONGEST_MS, targetMs + Math.max(20, targetMs / 4));
                }
                // Play what is left while fading out
                long left = Math.max(0, ready - (long) position - 4);
                for (int i = 0; i < BLOCK; i++) {
                    float g = i < left ? gain * (1 - (float) i / left) : 0;
                    long f = (long) position + i;
                    block[i * 2] = (short) (ring[(int) (f & MASK) * 2] * g);
                    block[i * 2 + 1] = (short) (ring[(int) (f & MASK) * 2 + 1] * g);
                }
                position += left;
                gain = 0;
            } else if (playing) {
                level += (waiting(position) - level) * 0.01;
                double error = (level - target) / RATE;                       // seconds
                // Gently, because the echo removal on the PC has to follow every change of delay
                double pull = Math.abs(error) > 0.1 ? 0.004 : 0.001;
                if (together) {
                    error = late / 1e6;
                    pull = Math.abs(error) > 0.015 ? 0.008 : Math.abs(error) > 0.006 ? 0.004 : 0.001;
                }
                double speed = 1 + Math.max(-pull, Math.min(pull, error * (together ? 0.2 : 0.02)));
                for (int i = 0; i < BLOCK; i++) {
                    long f = (long) position;
                    float t = (float) (position - f);
                    if (gain < 1) gain = Math.min(1, gain + 1f / 240);
                    for (int c = 0; c < 2; c++) {
                        // Four-point curve between samples; a straight line would dull the treble
                        float a = ring[(int) ((f - 1) & MASK) * 2 + c], b = ring[(int) (f & MASK) * 2 + c];
                        float d = ring[(int) ((f + 1) & MASK) * 2 + c], e = ring[(int) ((f + 2) & MASK) * 2 + c];
                        float v = b + 0.5f * t * (d - a + t * (2 * a - 5 * b + 4 * d - e + t * (3 * (b - d) + e - a)));
                        v *= gain;
                        block[i * 2 + c] = (short) Math.max(-32768, Math.min(32767, (int) (v + (v < 0 ? -0.5f : 0.5f))));
                    }
                    position += speed;
                }
                // While the connection is good, drift back to less delay
                if (automatic && direct && targetMs > enoughMs && System.nanoTime() - lastGap > 15_000_000_000L) {
                    targetMs = Math.max(enoughMs, targetMs - 10);
                    lastGap = System.nanoTime() - 13_000_000_000L; // one step every two seconds
                }
            } else {
                java.util.Arrays.fill(block, (short) 0);
                if (!quiet()) gapMs += 10;
            }
            long asked = System.nanoTime();
            int written = track.write(block, 0, block.length);
            if (calls && System.nanoTime() - asked > 80_000_000L) {
                // No app was recording, so nobody took the sound. What has piled up is too old for the one that starts now.
                resumed = System.nanoTime();
                if (playing) position = skipTo(position, target);
                level = target;
            }
            if (written < 0) { // the output device went away
                closed = true;
                System.out.println("error The phone stopped the sound");
            }
            sent += BLOCK;
            int ranDry = track.getUnderrunCount();
            if (blocks < 100) dry = ranDry; // filling it for the first time counts as well
            if (ranDry > dry) { // this phone was too busy to keep Android's own buffer filled, so keep more in it
                dry = ranDry;
                track.setBufferSizeInFrames(track.getBufferSizeInFrames() + BLOCK * 2);
            }
            if ((blocks++ & (stamped ? 31 : 3)) == 0 && (stamped = track.getTimestamp(stamp)))
                outputMs = (int) ((sent - stamp.framePosition) * 1000 / RATE - (System.nanoTime() - stamp.nanoTime) / 1_000_000);
        }
    }

    // ms waiting, delay wanted, gaps, ms of gap, pieces patched, pieces received, volume 0..100, output device type,
    // ms inside Android's own output, playing or asleep, ms behind the PC, ms behind that would be safe (-1 = not known yet)
    private static String report() {
        int volume = -1, device = -1;
        try { volume = getVolume(); } catch (Throwable e) { }
        try {
            AudioDeviceInfo routed = track.getRoutedDevice();
            if (routed != null) device = routed.getType();
        } catch (Throwable e) { }
        return "s " + waitingNow * 1000 / RATE + " " + targetMs + " " + gaps + " " + gapMs + " " + patched + " " + received + " " + volume
                + " " + device + " " + outputMs + " " + (track.getPlayState() == AudioTrack.PLAYSTATE_PLAYING ? 1 : 0)
                + " " + lagMs + " " + needMs + "\n";
    }

    // The same service the volume buttons use. Asked directly, because this program has no app context.
    private static Object audio;
    private static final int MUSIC = 3;

    private static Object audio() throws Exception {
        if (audio == null) {
            IBinder binder = (IBinder) Class.forName("android.os.ServiceManager").getMethod("getService", String.class).invoke(null, "audio");
            audio = Class.forName("android.media.IAudioService$Stub").getMethod("asInterface", IBinder.class).invoke(null, binder);
        }
        return audio;
    }

    private static int loudest() throws Exception {
        return (Integer) audio().getClass().getMethod("getStreamMaxVolume", int.class).invoke(audio(), MUSIC);
    }

    private static int getVolume() throws Exception {
        return Math.round((Integer) audio().getClass().getMethod("getStreamVolume", int.class).invoke(audio(), MUSIC) * 100f / loudest());
    }

    private static void setVolume(int percent) {
        try {
            int step = Math.round(percent * loudest() / 100f);
            if (percent > 0) step = Math.max(1, step);
            for (Method m : audio().getClass().getMethods()) {
                if (!m.getName().equals("setStreamVolume")) continue;
                Class<?>[] types = m.getParameterTypes();
                Object[] values = new Object[types.length]; // stream, step, flags, calling package, (attribution)
                values[0] = MUSIC;
                values[1] = step;
                values[2] = 0;
                if (types.length > 3) values[3] = "com.android.shell";
                m.invoke(audio(), values);
                return;
            }
        } catch (Throwable e) {
            try {
                Runtime.getRuntime().exec(new String[]{"cmd", "media_session", "volume", "--stream", "3", "--set", String.valueOf(Math.round(percent * 0.15f))});
            } catch (IOException ignored) { }
        }
    }
}
