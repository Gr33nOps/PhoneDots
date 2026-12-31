package phonedots;

import android.app.Application;
import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.pm.ApplicationInfo;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Looper;
import android.os.Process;

import io.github.jaredmdobson.concentus.OpusApplication;
import io.github.jaredmdobson.concentus.OpusEncoder;

import java.io.File;
import java.io.FileInputStream;
import java.io.OutputStream;
import java.io.PrintStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.Method;

/**
 * Puts the PC's voice in place of this phone's microphone, for every app at once, and can take the sound of those
 * apps to the PC. Android has "audio policies" for this. Programs started over adb may use them, normal apps may not.
 * Everything goes back to normal as soon as this program ends, however it ends.
 */
final class Calls {
    private static final int RATE = 48000, PIECE = 960;
    private static final int LOOP_BACK = 2, MATCH_USAGE = 1, MATCH_MIC_KIND = 2, INJECTOR = 1;

    // Every kind of microphone that apps ask for. The unprocessed one (9) is left out: with it PhoneDots itself
    // still gets the real microphone, so one phone can be the mic and the phone that makes the call.
    private static final int[] MIC_KINDS = {0, 1, 5, 6, 7};
    // Sound of unknown use, media, calls, their tones, and games. Alarms, ringing and notifications stay on the phone.
    private static final int[] USAGES = {0, 1, 2, 3, 14};

    interface Sender { void send(int number, byte[] piece) throws Exception; }

    private static Context context;
    private static AudioManager manager;
    private static Object micPolicy, micMix;
    private static volatile Thread hearing;

    /** From here on apps get what is written to track() as their microphone. */
    static void begin() throws Exception {
        if (Build.VERSION.SDK_INT < 29) throw new Exception("This needs Android 10 or newer");
        PrintStream errors = System.err;
        System.setErr(new PrintStream(new OutputStream() { public void write(int b) { } })); // some phones complain here for nothing
        try { context = makeContext(); } finally { System.setErr(errors); }
        manager = AudioManager.class.getConstructor(Context.class).newInstance(context);

        Object rules = make("AudioMixingRule$Builder");
        rules.getClass().getMethod("setTargetMixRole", int.class).invoke(rules, INJECTOR);
        Method kindOf = AudioAttributes.Builder.class.getMethod("setInternalCapturePreset", int.class);
        for (int kind : MIC_KINDS) {
            AudioAttributes.Builder attributes = new AudioAttributes.Builder();
            kindOf.invoke(attributes, kind);
            addRule(rules, attributes.build(), MATCH_MIC_KIND);
        }
        micMix = mix(rules);
        micPolicy = register(micMix);
        endOlder(); // only now, so that the real microphone isn't heard in between
    }

    static AudioTrack track() throws Exception {
        AudioTrack track = (AudioTrack) micPolicy.getClass().getMethod("createAudioTrackSource", type("AudioMix")).invoke(micPolicy, micMix);
        if (track == null) throw new Exception("This phone doesn't let its microphone be replaced");
        track.setBufferSizeInFrames(RATE / 25); // its own choice waits twice as long
        return track;
    }

    /** Takes the sound of this phone's apps away from its speaker and sends it. */
    static synchronized void hear(boolean on, Sender sender) {
        if (on == (hearing != null)) return;
        if (!on) {
            hearing = null;
            return;
        }
        Thread thread = hearing = new Thread(() -> {
            Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
            Object policy = null;
            AudioRecord record = null;
            try {
                Object rules = make("AudioMixingRule$Builder");
                for (int usage : USAGES) addRule(rules, new AudioAttributes.Builder().setUsage(usage).build(), MATCH_USAGE);
                Object mix = mix(rules);
                policy = register(mix);
                record = (AudioRecord) policy.getClass().getMethod("createAudioRecordSink", type("AudioMix")).invoke(policy, mix);
                if (record == null) throw new Exception("no recorder");
                OpusEncoder encoder = new OpusEncoder(RATE, 2, OpusApplication.OPUS_APPLICATION_AUDIO);
                encoder.setBitrate(128000);
                encoder.setComplexity(4);
                short[] sound = new short[PIECE * 2];
                byte[] packed = new byte[1500];
                record.startRecording();
                int number = 0, silent = 0;
                while (hearing == Thread.currentThread()) {
                    for (int filled = 0; filled < sound.length; ) {
                        int read = record.read(sound, filled, sound.length - filled);
                        if (read <= 0) throw new Exception("recorder stopped " + read);
                        filled += read;
                    }
                    int peak = 0;
                    for (short s : sound) peak = Math.max(peak, Math.abs(s));
                    silent = peak == 0 ? silent + 1 : 0;
                    if (silent > 50) continue; // a second of nothing: rest until there is sound again
                    int length = encoder.encode(sound, 0, PIECE, packed, 0, packed.length);
                    byte[] piece = java.util.Arrays.copyOf(packed, length);
                    sender.send(number++, piece);
                }
            } catch (Throwable e) {
                System.out.println("hear " + cause(e));
            } finally {
                if (record != null) record.release();
                if (policy != null) unregister(policy);
            }
        });
        thread.start();
    }

    /**
     * The PC went away without saying so, perhaps in the middle of a call. For a moment apps hear nothing rather than
     * the real microphone, so that the PC can come back without anyone noticing.
     */
    static void hold(AudioTrack track, long ms) {
        short[] silence = new short[960];
        long until = System.nanoTime() + ms * 1_000_000;
        try {
            track.play();
            while (System.nanoTime() < until) {
                track.write(silence, 0, silence.length, AudioTrack.WRITE_NON_BLOCKING);
                Thread.sleep(8);
            }
        } catch (Throwable ignored) { }
    }

    /** Ends one that is still holding the microphone. */
    private static void endOlder() {
        File[] all = new File("/proc").listFiles();
        if (all == null) return;
        for (File one : all) {
            int id;
            try { id = Integer.parseInt(one.getName()); } catch (NumberFormatException e) { continue; }
            if (id == Process.myPid()) continue;
            try (FileInputStream in = new FileInputStream(new File(one, "cmdline"))) {
                byte[] text = new byte[512];
                int length = in.read(text);
                if (length <= 0) continue;
                String line = new String(text, 0, length, "UTF-8").replace('\0', ' ').trim();
                if (line.startsWith("app_process") && line.contains(" phonedots.Speaker ") && line.endsWith(" calls")) Process.killProcess(id);
            } catch (Exception ignored) { } // not ours to read
        }
    }

    // ---- Parts of Android that apps can't see ----

    private static Class<?> type(String name) throws Exception { return Class.forName("android.media.audiopolicy." + name); }
    private static Object make(String name) throws Exception { return type(name).getConstructor().newInstance(); }

    private static void addRule(Object rules, AudioAttributes attributes, int match) throws Exception {
        rules.getClass().getMethod("addRule", AudioAttributes.class, int.class).invoke(rules, attributes, match);
    }

    private static Object mix(Object rules) throws Exception {
        Object builder = type("AudioMix$Builder").getConstructor(type("AudioMixingRule")).newInstance(rules.getClass().getMethod("build").invoke(rules));
        builder.getClass().getMethod("setFormat", AudioFormat.class).invoke(builder, new AudioFormat.Builder().setSampleRate(RATE)
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build());
        builder.getClass().getMethod("setRouteFlags", int.class).invoke(builder, LOOP_BACK);
        return builder.getClass().getMethod("build").invoke(builder);
    }

    private static Object register(Object mix) throws Exception {
        Object builder = type("AudioPolicy$Builder").getConstructor(Context.class).newInstance(context);
        builder.getClass().getMethod("addMix", type("AudioMix")).invoke(builder, mix);
        builder.getClass().getMethod("setLooper", Looper.class).invoke(builder, Looper.getMainLooper());
        Object policy = builder.getClass().getMethod("build").invoke(builder);
        int result = (Integer) AudioManager.class.getMethod("registerAudioPolicy", type("AudioPolicy")).invoke(manager, policy);
        if (result != 0) throw new Exception("This phone doesn't let its microphone be replaced");
        return policy;
    }

    private static void unregister(Object policy) {
        try { AudioManager.class.getMethod("unregisterAudioPolicy", type("AudioPolicy")).invoke(manager, policy); } catch (Throwable ignored) { }
    }

    static String cause(Throwable e) {
        while (e.getCause() != null) e = e.getCause();
        return e instanceof SecurityException ? "This phone doesn't let its microphone be replaced" : e.getMessage() != null ? e.getMessage() : e.toString();
    }

    /** Android's sound classes want to know which app is asking. This program is no app, so it answers as the shell. */
    private static Context makeContext() throws Exception {
        Class<?> type = Class.forName("android.app.ActivityThread");
        Constructor<?> constructor = type.getDeclaredConstructor();
        constructor.setAccessible(true);
        Object thread = constructor.newInstance();
        set(type, null, "sCurrentActivityThread", thread);
        set(type, thread, "mSystemThread", true);
        Context shell = new Shell((Context) type.getDeclaredMethod("getSystemContext").invoke(thread));
        try {
            Class<?> data = Class.forName("android.app.ActivityThread$AppBindData");
            Constructor<?> dataConstructor = data.getDeclaredConstructor();
            dataConstructor.setAccessible(true);
            Object bound = dataConstructor.newInstance();
            ApplicationInfo info = new ApplicationInfo();
            info.packageName = Shell.NAME;
            set(data, bound, "appInfo", info);
            set(type, thread, "mBoundApplication", bound);
            Application app = new Application();
            set(ContextWrapper.class, app, "mBase", shell);
            set(type, thread, "mInitialApplication", app);
        } catch (Throwable ignored) { } // only newer versions ask for it
        return shell;
    }

    private static void set(Class<?> type, Object of, String name, Object value) throws Exception {
        Field field = type.getDeclaredField(name);
        field.setAccessible(true);
        field.set(of, value);
    }

    private static final class Shell extends ContextWrapper {
        static final String NAME = "com.android.shell";
        Shell(Context base) { super(base); }
        @Override public String getPackageName() { return NAME; }
        @Override public String getOpPackageName() { return NAME; }
        @Override public Context getApplicationContext() { return this; }
        @Override public AttributionSource getAttributionSource() { return new AttributionSource.Builder(Process.myUid()).setPackageName(NAME).build(); }
    }
}
