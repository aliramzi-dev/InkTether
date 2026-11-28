package com.inktether.pad;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RectF;
import android.graphics.Typeface;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Bundle;
import android.provider.Settings;
import android.text.InputType;
import android.util.DisplayMetrics;
import android.view.Gravity;
import android.view.HapticFeedbackConstants;
import android.view.MotionEvent;
import android.view.View;
import android.view.WindowManager;
import android.widget.EditText;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.util.concurrent.ArrayBlockingQueue;
import java.util.concurrent.TimeUnit;

/**
 * InkTether pad. While in the foreground it connects to 127.0.0.1:47800, which `adb reverse`
 * (set up by InkTether.exe) tunnels over the USB cable to the PC. Without a cable it listens for
 * the PC's Wi-Fi beacon and connects over the network with a pairing code. Leaving the app closes
 * the socket, so the PC drops out of pen mode.
 *
 * Wire format v2, little-endian:
 *   pad -> PC once:  "INKT", u8 version=2, i32 screenW, i32 screenH, u16 nameLen, name, u16 codeLen, code (UTF-8)
 *   PC -> pad once:  i32 status (1 ok, 2 busy, 3 pad too old, 4 wrong code), u16 nameLen, PC name
 *   PC -> pad:       u8 type, i32 len, body. 1 config: i32 w, i32 h, i32 buttonAction, u8 mirror,
 *                    u8 presentation, u8 gestures. 2 mirror frame: JPEG.
 *   pad -> PC:       13 bytes. Pen: u8 flags, f32 x (0..1), f32 y (0..1), f32 pressure (0..1).
 *                    Command: u8 0x40, u8 command, f32 a, f32 b, 3 spare bytes.
 * Wi-Fi beacon (UDP 47801 broadcast): "INKT2|tcpPort|PC name".
 */
public class MainActivity extends Activity {
    static final int USB_PORT = 47800, BEACON_PORT = 47801;
    static final int IN_RANGE = 1, CONTACT = 2, BUTTON = 4, ERASE = 8, COMMAND = 0x40, HEARTBEAT = 0x80;
    static final int CMD_UNDO = 1, CMD_REDO = 2, CMD_SAVE = 3, CMD_MIRROR = 4, CMD_PRESENT = 5,
            CMD_SCROLL = 6, CMD_ZOOM = 7, CMD_NEXT = 8, CMD_PREV = 9, CMD_LASER = 10, CMD_BLACK = 11;
    static final int WAITING = 0, CONNECTED = 1, BUSY = 2, OLD_PC = 3, NEED_CODE = 4;
    static final int MSG_CONFIG = 1, MSG_FRAME = 2;
    static final int PEN_BUTTONS = MotionEvent.BUTTON_STYLUS_PRIMARY | MotionEvent.BUTTON_SECONDARY;
    static final String[] ACTIONS = {"Eraser", "Windows eraser", "Right click", "Undo"};

    private final ArrayBlockingQueue<byte[]> queue = new ArrayBlockingQueue<>(1024);
    private volatile boolean running, viaWifi, asking, codeDeclined;
    private volatile int state = WAITING;
    private volatile String pcName = "";
    private volatile Socket socket;
    // pushed by the PC
    private volatile int buttonAction;
    private volatile boolean mirror, presentation, gestures;
    private volatile Bitmap frame;
    // local: the toolbar's eraser button keeps the pen erasing until tapped again
    private volatile boolean eraseLatch;
    private Thread netThread;
    private PadView pad;
    private SharedPreferences prefs;
    private WifiManager.MulticastLock multicast;

    @Override
    protected void onCreate(Bundle saved) {
        super.onCreate(saved);
        getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
        prefs = getSharedPreferences("pad", MODE_PRIVATE);
        WifiManager wifi = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
        if (wifi != null) multicast = wifi.createMulticastLock("inktether-beacon");
        pad = new PadView(this);
        setContentView(pad);
    }

    @Override
    protected void onResume() {
        super.onResume();
        hideBars();
        if (multicast != null) multicast.acquire(); // some phones filter broadcasts without it
        running = true;
        codeDeclined = false;
        netThread = new Thread(this::netLoop, "inktether-net");
        netThread.start();
    }

    @Override
    protected void onPause() {
        running = false;
        Socket s = socket;
        if (s != null) try { s.close(); } catch (IOException ignored) { }
        netThread.interrupt();
        if (multicast != null && multicast.isHeld()) multicast.release();
        super.onPause();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        super.onWindowFocusChanged(hasFocus);
        if (hasFocus) hideBars();
    }

    @SuppressWarnings("deprecation")
    private void hideBars() {
        getWindow().getDecorView().setSystemUiVisibility(
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY | View.SYSTEM_UI_FLAG_HIDE_NAVIGATION
                        | View.SYSTEM_UI_FLAG_FULLSCREEN | View.SYSTEM_UI_FLAG_LAYOUT_STABLE
                        | View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION | View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN);
    }

    private String deviceName() {
        String n = Settings.Global.getString(getContentResolver(), "device_name");
        return n != null && !n.isEmpty() ? n : Build.MODEL;
    }

    // ---------- network: USB first, then Wi-Fi ----------

    private void netLoop() {
        while (running) {
            int st = connect("127.0.0.1", USB_PORT, "", false);
            if (st == WAITING && running) {
                String[] beacon = listenBeacon(1500); // {host, port, PC name}
                if (beacon != null) {
                    String key = "code:" + beacon[2];
                    String code = prefs.getString(key, null);
                    if (code == null) {
                        st = NEED_CODE;
                        pcName = beacon[2];
                        askCode(beacon[2]);
                    } else {
                        st = connect(beacon[0], Integer.parseInt(beacon[1]), code, true);
                        if (st == NEED_CODE) {
                            prefs.edit().remove(key).apply();
                            askCode(beacon[2]);
                        }
                    }
                }
            }
            state = st;
            runOnUiThread(pad::invalidate);
            if (running) try { Thread.sleep(st == BUSY ? 2000 : 1000); } catch (InterruptedException ignored) { }
        }
    }

    /** Runs one session; returns the state to show afterwards. */
    private int connect(String host, int port, String code, boolean wifi) {
        try (Socket s = new Socket()) {
            s.connect(new InetSocketAddress(host, port), wifi ? 2000 : 1000);
            s.setTcpNoDelay(true);
            socket = s;
            OutputStream out = s.getOutputStream();
            out.write(clientHello(code));
            DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 65536));
            int status = Integer.reverseBytes(in.readInt());
            byte[] name = new byte[Short.reverseBytes(in.readShort()) & 0xFFFF];
            in.readFully(name);
            pcName = new String(name, StandardCharsets.UTF_8);
            if (status == 2) return BUSY;
            if (status == 3) return OLD_PC;
            if (status != 1) return NEED_CODE;

            viaWifi = wifi;
            queue.clear();
            new Thread(() -> readLoop(in, s), "inktether-read").start();
            state = CONNECTED;
            runOnUiThread(pad::invalidate);
            byte[] beat = packet(HEARTBEAT, 0, 0, 0);
            while (running && !s.isClosed()) {
                byte[] p = queue.poll(500, TimeUnit.MILLISECONDS);
                out.write(p != null ? p : beat);
            }
        } catch (IOException | InterruptedException | RuntimeException e) {
            // PC not reachable yet, or went away: the loop retries
        } finally {
            socket = null;
            frame = null;
        }
        return WAITING;
    }

    private void readLoop(DataInputStream in, Socket s) {
        try {
            while (true) {
                int type = in.readUnsignedByte();
                int len = Integer.reverseBytes(in.readInt());
                if (len < 0 || len > 16_000_000) throw new IOException("bad message length");
                byte[] body = new byte[len];
                in.readFully(body);
                if (type == MSG_CONFIG) applyConfig(body);
                else if (type == MSG_FRAME && mirror) {
                    Bitmap b = BitmapFactory.decodeByteArray(body, 0, len);
                    if (b != null) {
                        frame = b;
                        pad.postInvalidate();
                    }
                }
            }
        } catch (IOException e) {
            try { s.close(); } catch (IOException ignored) { } // wakes the writer loop
        }
    }

    private void applyConfig(byte[] body) {
        ByteBuffer b = ByteBuffer.wrap(body).order(ByteOrder.LITTLE_ENDIAN);
        int w = b.getInt(), h = b.getInt();
        buttonAction = b.getInt();
        mirror = b.get() != 0;
        presentation = b.get() != 0;
        gestures = b.get() != 0;
        if (!mirror) frame = null;
        runOnUiThread(() -> pad.setScreen(w, h));
    }

    private String[] listenBeacon(int timeoutMs) {
        try (DatagramSocket ds = new DatagramSocket(null)) {
            ds.setReuseAddress(true);
            ds.bind(new InetSocketAddress(BEACON_PORT));
            ds.setSoTimeout(timeoutMs);
            byte[] buf = new byte[512];
            DatagramPacket p = new DatagramPacket(buf, buf.length);
            ds.receive(p);
            String[] parts = new String(buf, 0, p.getLength(), StandardCharsets.UTF_8).split("\\|", 3);
            if (parts.length == 3 && parts[0].equals("INKT2"))
                return new String[]{p.getAddress().getHostAddress(), parts[1], parts[2]};
        } catch (IOException | RuntimeException ignored) {
            // no PC on this network has Wi-Fi turned on
        }
        return null;
    }

    private void askCode(String pc) {
        if (asking || codeDeclined) return;
        asking = true;
        runOnUiThread(() -> {
            EditText field = new EditText(this);
            field.setInputType(InputType.TYPE_CLASS_NUMBER);
            field.setGravity(Gravity.CENTER);
            field.setTextSize(24);
            new AlertDialog.Builder(this)
                    .setTitle("Connect over Wi-Fi to " + pc)
                    .setMessage("Enter the pairing code shown in the InkTether window on Windows.")
                    .setView(field)
                    .setPositiveButton("Connect", (d, w) -> {
                        prefs.edit().putString("code:" + pc, field.getText().toString().trim()).apply();
                        asking = false;
                    })
                    .setNegativeButton("Cancel", (d, w) -> { codeDeclined = true; asking = false; })
                    .setOnCancelListener(d -> { codeDeclined = true; asking = false; })
                    .show();
        });
    }

    private byte[] clientHello(String code) {
        DisplayMetrics m = getResources().getDisplayMetrics();
        byte[] name = deviceName().getBytes(StandardCharsets.UTF_8);
        byte[] pin = code.getBytes(StandardCharsets.UTF_8);
        return ByteBuffer.allocate(4 + 1 + 8 + 2 + name.length + 2 + pin.length).order(ByteOrder.LITTLE_ENDIAN)
                .put("INKT".getBytes(StandardCharsets.US_ASCII)).put((byte) 2)
                .putInt(Math.max(m.widthPixels, m.heightPixels)).putInt(Math.min(m.widthPixels, m.heightPixels))
                .putShort((short) name.length).put(name)
                .putShort((short) pin.length).put(pin).array();
    }

    void send(int flags, float x, float y, float pressure) {
        if (state == CONNECTED) queue.offer(packet(flags, x, y, pressure));
    }

    void command(int cmd, float a, float b) {
        if (state == CONNECTED)
            queue.offer(ByteBuffer.allocate(13).order(ByteOrder.LITTLE_ENDIAN)
                    .put((byte) COMMAND).put((byte) cmd).putFloat(a).putFloat(b).array());
    }

    static byte[] packet(int flags, float x, float y, float pressure) {
        return ByteBuffer.allocate(13).order(ByteOrder.LITTLE_ENDIAN)
                .put((byte) flags).putFloat(x).putFloat(y).putFloat(pressure).array();
    }

    static float clamp(float v) {
        return v < 0 ? 0 : (v > 1 ? 1 : v);
    }

    /**
     * The drawing surface has the PC target's proportions, so every point on it is the same point
     * on the PC. A toolbar on the left holds shortcuts; two fingers scroll and zoom.
     */
    class PadView extends View {
        static final int SLATE = 0xFF1B2230, SURFACE = 0xFF222B3B, RAISED = 0xFF2C3749, GRID = 0xFF35425A, LINE = 0xFF3A4760;
        static final int TEXT = 0xFFE6EAF2, MUTED = 0xFF8A94A8, INK = 0xFF5B8CFF, OK = 0xFF3CCB9C;
        static final int HOVER = 0xFF36B9E0, TOUCH = 0xFFF0523D, ERASER = 0xFFF2B33D;

        static final int T_UNDO = 0, T_REDO = 1, T_ERASE = 2, T_SAVE = 3, T_MIRROR = 4, T_PRESENT = 5,
                T_PREV = 6, T_NEXT = 7, T_LASER = 8, T_BLACK = 9, T_EXIT = 10;
        final int[] normalTools = {T_UNDO, T_REDO, T_ERASE, T_SAVE, T_MIRROR, T_PRESENT};
        final int[] presentTools = {T_PREV, T_NEXT, T_LASER, T_BLACK, T_EXIT};
        final String[] toolNames = {"Undo", "Redo", "Eraser", "Save", "Mirror", "Present",
                "Prev", "Next", "Laser", "Black", "End"};

        private final float dp;
        private final Paint fill = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint title = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint body = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint brand = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint label = new Paint(Paint.ANTI_ALIAS_FLAG);
        private final Paint image = new Paint(Paint.FILTER_BITMAP_FLAG);
        private final RectF area = new RectF();
        private final RectF bar = new RectF();
        private final RectF tmp = new RectF();
        private final RectF glyphBox = new RectF();
        private final Path path = new Path();
        private float aspect = 16f / 9f;
        private float dotX = -1, dotY;
        private boolean dotContact, dotButton, penOnBar;
        private int pressedTool = -1;

        // two-finger gesture: 0 none, 1 undecided, 2 pan, 3 zoom
        private int gesture;
        private float startX, startY, startSpan, lastX, lastY, lastSpan;

        // Android sends HOVER_EXIT right before every pen-down; wait a moment so a tap
        // doesn't look like "pen left the screen" to Windows.
        private final Runnable leave = () -> {
            send(0, 0, 0, 0);
            dotX = -1;
            invalidate();
        };
        private final Runnable unpress = () -> { pressedTool = -1; invalidate(); };

        PadView(Context c) {
            super(c);
            dp = getResources().getDisplayMetrics().density;
            stroke.setStyle(Paint.Style.STROKE);
            stroke.setStrokeCap(Paint.Cap.ROUND);
            stroke.setStrokeJoin(Paint.Join.ROUND);
            title.setColor(TEXT);
            title.setTextSize(22 * dp);
            title.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            body.setColor(MUTED);
            body.setTextSize(15 * dp);
            brand.setColor(TEXT);
            brand.setTextSize(15 * dp);
            brand.setTypeface(Typeface.create("sans-serif-medium", Typeface.BOLD));
            brand.setLetterSpacing(0.02f);
            label.setTextSize(10.5f * dp);
            label.setTextAlign(Paint.Align.CENTER);
        }

        void setScreen(int w, int h) {
            if (w > 0 && h > 0) aspect = (float) w / h;
            layoutArea();
            invalidate();
        }

        @Override
        protected void onSizeChanged(int w, int h, int oldw, int oldh) {
            layoutArea();
        }

        private void layoutArea() {
            float w = getWidth(), h = getHeight();
            if (w == 0 || h == 0) return;
            float barW = 68 * dp, gap = 10 * dp;
            bar.set(gap, gap, gap + barW, h - gap);
            float left = bar.right + gap, aw = w - left - gap, ah = aw / aspect;
            if (ah > h) { ah = h; aw = h * aspect; }
            float x0 = left + (w - left - gap - aw) / 2;
            area.set(x0, (h - ah) / 2, x0 + aw, (h + ah) / 2);
        }

        private int[] tools() {
            return presentation ? presentTools : normalTools;
        }

        private RectF toolRect(int i, int n, RectF out) {
            float slot = Math.min(66 * dp, (bar.height() - 16 * dp) / n);
            float top = bar.centerY() - slot * n / 2 + i * slot;
            out.set(bar.left + 6 * dp, top + 3 * dp, bar.right - 6 * dp, top + slot - 3 * dp);
            return out;
        }

        @Override
        protected void onDraw(Canvas c) {
            c.drawColor(SLATE);
            int st = state;
            Bitmap shot = frame;
            if (shot != null) {
                c.drawBitmap(shot, null, area, image);
            } else {
                fill.setColor(SURFACE);
                c.drawRect(area, fill);
                // dot grid on the target's proportions
                fill.setColor(GRID);
                for (int i = 1; i < 16; i++)
                    for (int j = 1; j < 9; j++)
                        c.drawCircle(area.left + area.width() * i / 16f, area.top + area.height() * j / 9f, 1.4f * dp, fill);
            }

            // crop marks at the live edges
            stroke.setColor(st == CONNECTED ? (presentation ? ERASER : INK) : LINE);
            stroke.setStrokeWidth(2.5f * dp);
            float m = 22 * dp, in = 1.25f * dp;
            cropMark(c, area.left + in, area.top + in, m, m);
            cropMark(c, area.right - in, area.top + in, -m, m);
            cropMark(c, area.left + in, area.bottom - in, m, -m);
            cropMark(c, area.right - in, area.bottom - in, -m, -m);

            drawBar(c, st == CONNECTED);
            boolean penHere = dotX >= 0;
            boolean roomAbove = area.top >= 44 * dp;
            // the header sits above the area, or inside it when there is no room and nothing to cover
            if (roomAbove || (!penHere && shot == null)) drawHeader(c, st, roomAbove ? area.top / 2 : area.top + 30 * dp);
            if (st != CONNECTED) drawGuide(c, st);
            if (penHere) drawCursor(c);
        }

        private void cropMark(Canvas c, float x, float y, float dx, float dy) {
            c.drawLine(x, y, x + dx, y, stroke);
            c.drawLine(x, y, x, y + dy, stroke);
        }

        private void drawBar(Canvas c, boolean live) {
            fill.setColor(SURFACE);
            c.drawRoundRect(bar, 16 * dp, 16 * dp, fill);
            int[] t = tools();
            for (int i = 0; i < t.length; i++) {
                RectF r = toolRect(i, t.length, tmp);
                boolean on = (t[i] == T_ERASE && eraseLatch) || (t[i] == T_MIRROR && mirror);
                if (on || pressedTool == t[i]) {
                    fill.setColor(on ? (t[i] == T_ERASE ? 0x33F2B33D : 0x335B8CFF) : RAISED);
                    c.drawRoundRect(r, 12 * dp, 12 * dp, fill);
                }
                int color = !live ? LINE : on ? (t[i] == T_ERASE ? ERASER : INK) : TEXT;
                boolean labelled = r.height() > 50 * dp;
                float s = Math.min(22 * dp, r.height() * 0.38f);
                glyph(c, t[i], r.centerX(), r.centerY() - (labelled ? 7 * dp : 0), s, color);
                if (labelled) {
                    label.setColor(live ? MUTED : LINE);
                    c.drawText(toolNames[t[i]], r.centerX(), r.bottom - 7 * dp, label);
                }
            }
        }

        private void glyph(Canvas c, int t, float x, float y, float s, int color) {
            stroke.setColor(color);
            stroke.setStrokeWidth(2 * dp);
            fill.setColor(color);
            float h = s / 2;
            RectF g = glyphBox;
            switch (t) {
                case T_UNDO:
                case T_REDO: {
                    c.save();
                    if (t == T_REDO) c.scale(-1, 1, x, y);
                    g.set(x - h, y - h * 0.7f, x + h, y + h * 1.1f);
                    c.drawArc(g, 200, 230, false, stroke);
                    float ax = x - h * 0.94f, ay = y - h * 0.15f; // where the arc starts
                    c.drawLine(ax, ay, ax - h * 0.05f, ay - h * 0.62f, stroke);
                    c.drawLine(ax, ay, ax + h * 0.58f, ay - h * 0.08f, stroke);
                    c.restore();
                    break;
                }
                case T_ERASE:
                    c.save();
                    c.rotate(-40, x, y);
                    g.set(x - h, y - h * 0.45f, x + h, y + h * 0.45f);
                    c.drawRoundRect(g, 3 * dp, 3 * dp, stroke);
                    c.drawLine(x - h * 0.2f, y - h * 0.45f, x - h * 0.2f, y + h * 0.45f, stroke);
                    c.restore();
                    break;
                case T_SAVE:
                    g.set(x - h * 0.85f, y - h * 0.85f, x + h * 0.85f, y + h * 0.85f);
                    c.drawRoundRect(g, 3 * dp, 3 * dp, stroke);
                    c.drawRect(x - h * 0.45f, y - h * 0.85f, x + h * 0.35f, y - h * 0.3f, stroke);
                    c.drawLine(x - h * 0.45f, y + h * 0.35f, x + h * 0.45f, y + h * 0.35f, stroke);
                    break;
                case T_MIRROR:
                    g.set(x - h, y - h * 0.75f, x + h, y + h * 0.45f);
                    c.drawRoundRect(g, 3 * dp, 3 * dp, stroke);
                    c.drawLine(x, y + h * 0.45f, x, y + h * 0.85f, stroke);
                    c.drawLine(x - h * 0.45f, y + h * 0.85f, x + h * 0.45f, y + h * 0.85f, stroke);
                    break;
                case T_PRESENT:
                    g.set(x - h, y - h * 0.8f, x + h, y + h * 0.5f);
                    c.drawRoundRect(g, 3 * dp, 3 * dp, stroke);
                    path.reset();
                    path.moveTo(x - h * 0.25f, y - h * 0.5f);
                    path.lineTo(x + h * 0.4f, y - h * 0.15f);
                    path.lineTo(x - h * 0.25f, y + h * 0.2f);
                    path.close();
                    c.drawPath(path, fill);
                    c.drawLine(x - h * 0.5f, y + h, x, y + h * 0.5f, stroke);
                    c.drawLine(x + h * 0.5f, y + h, x, y + h * 0.5f, stroke);
                    break;
                case T_PREV:
                case T_NEXT: {
                    float d = t == T_NEXT ? 1 : -1;
                    c.drawLine(x - d * h * 0.35f, y - h * 0.8f, x + d * h * 0.45f, y, stroke);
                    c.drawLine(x + d * h * 0.45f, y, x - d * h * 0.35f, y + h * 0.8f, stroke);
                    break;
                }
                case T_LASER:
                    c.drawCircle(x, y, h * 0.3f, fill);
                    c.drawCircle(x, y, h * 0.8f, stroke);
                    break;
                case T_BLACK:
                    g.set(x - h * 0.8f, y - h * 0.65f, x + h * 0.8f, y + h * 0.65f);
                    c.drawRoundRect(g, 3 * dp, 3 * dp, fill);
                    break;
                case T_EXIT:
                    c.drawLine(x - h * 0.6f, y - h * 0.6f, x + h * 0.6f, y + h * 0.6f, stroke);
                    c.drawLine(x + h * 0.6f, y - h * 0.6f, x - h * 0.6f, y + h * 0.6f, stroke);
                    break;
            }
        }

        private void drawHeader(Canvas c, int st, float cy) {
            float left = area.left + 28 * dp;
            brand.setTextAlign(Paint.Align.LEFT);
            c.drawText("InkTether", left, cy + 5 * dp, brand);

            String text;
            int color;
            if (st == CONNECTED) {
                text = "Connected to " + pcName + (viaWifi ? " (Wi-Fi)" : " (USB)") + "  |  "
                        + (presentation ? "Presentation mode" : "Pen button: " + ACTIONS[Math.max(0, Math.min(3, buttonAction))]);
                color = presentation ? ERASER : OK;
            } else if (st == BUSY) {
                text = "Another device is connected to " + pcName;
                color = ERASER;
            } else if (st == NEED_CODE) {
                text = "Wi-Fi pairing code required";
                color = ERASER;
            } else if (st == OLD_PC) {
                text = "Windows app is out of date";
                color = TOUCH;
            } else {
                text = "Waiting for the PC";
                color = MUTED;
            }
            body.setTextAlign(Paint.Align.RIGHT);
            body.setColor(st == WAITING ? MUTED : TEXT);
            float right = area.right - 28 * dp;
            c.drawText(text, right, cy + 5 * dp, body);
            float tw = body.measureText(text);
            fill.setColor(color);
            c.drawCircle(right - tw - 12 * dp, cy, 4.5f * dp, fill);
            body.setColor(MUTED);
        }

        private void drawGuide(Canvas c, int st) {
            float cx = area.centerX(), cy = area.centerY();
            title.setTextAlign(Paint.Align.CENTER);
            body.setTextAlign(Paint.Align.CENTER);
            if (st == BUSY) {
                c.drawText("The pen is in use on another device", cx, cy - 10 * dp, title);
                c.drawText("Close the app on that device and this one connects automatically.", cx, cy + 24 * dp, body);
                return;
            }
            if (st == OLD_PC) {
                c.drawText("Update InkTether on Windows", cx, cy - 10 * dp, title);
                c.drawText("This app is newer than the Windows app.", cx, cy + 24 * dp, body);
                return;
            }
            if (st == NEED_CODE) {
                c.drawText("Wi-Fi connection to " + pcName, cx, cy - 10 * dp, title);
                c.drawText("Enter the 4-digit code shown in the InkTether window on Windows.", cx, cy + 24 * dp, body);
                return;
            }
            c.drawText("Not connected to a PC", cx, cy - 70 * dp, title);
            String[] steps = {
                    "1. Plug the USB cable into your PC",
                    "2. Open InkTether on Windows",
                    "3. First time only: allow USB debugging on this device",
                    "Or without a cable: turn on Wi-Fi connection in InkTether (both on the same network)",
            };
            for (int i = 0; i < steps.length; i++)
                c.drawText(steps[i], cx, cy - 22 * dp + i * 30 * dp, body);
        }

        private void drawCursor(Canvas c) {
            boolean erasing = !presentation && (eraseLatch || (dotButton && buttonAction <= 1));
            int color = presentation ? TOUCH : erasing ? ERASER : dotContact ? TOUCH : HOVER;
            stroke.setColor(color);
            stroke.setStrokeWidth(2 * dp);
            float r = 14 * dp;
            if (erasing) {
                tmp.set(dotX - r, dotY - r, dotX + r, dotY + r);
                c.drawRoundRect(tmp, 4 * dp, 4 * dp, stroke);
            } else {
                c.drawCircle(dotX, dotY, r, stroke);
            }
            if (dotContact || presentation) {
                fill.setColor(color);
                c.drawCircle(dotX, dotY, 3.5f * dp, fill);
            }
        }

        // ---------- input ----------

        private boolean isPen(MotionEvent e) {
            int t = e.getToolType(0);
            return t == MotionEvent.TOOL_TYPE_STYLUS || t == MotionEvent.TOOL_TYPE_ERASER;
        }

        private void emit(MotionEvent e, int flags, int hist) {
            float x = hist < 0 ? e.getX() : e.getHistoricalX(hist);
            float y = hist < 0 ? e.getY() : e.getHistoricalY(hist);
            float p = hist < 0 ? e.getPressure() : e.getHistoricalPressure(hist);
            boolean button = (e.getButtonState() & PEN_BUTTONS) != 0
                    || e.getToolType(0) == MotionEvent.TOOL_TYPE_ERASER;
            if (button) flags |= BUTTON;
            if (eraseLatch) flags |= ERASE;
            float nx = clamp((x - area.left) / area.width());
            float ny = clamp((y - area.top) / area.height());
            send(flags, nx, ny, (flags & CONTACT) != 0 ? clamp(p) : 0);
            dotX = area.left + nx * area.width();
            dotY = area.top + ny * area.height();
            dotButton = button;
        }

        private void emitAll(MotionEvent e, int flags) {
            for (int i = 0; i < e.getHistorySize(); i++) emit(e, flags, i);
            emit(e, flags, -1);
            dotContact = (flags & CONTACT) != 0;
            invalidate();
        }

        /** Toolbar tap by pen or finger; false when the point is not on the toolbar. */
        private boolean tapBar(float x, float y) {
            if (!bar.contains(x, y)) return false;
            int[] t = tools();
            for (int i = 0; i < t.length; i++) {
                if (!toolRect(i, t.length, tmp).contains(x, y)) continue;
                pressedTool = t[i];
                removeCallbacks(unpress);
                postDelayed(unpress, 160);
                switch (t[i]) {
                    case T_UNDO: command(CMD_UNDO, 0, 0); break;
                    case T_REDO: command(CMD_REDO, 0, 0); break;
                    case T_ERASE: eraseLatch = !eraseLatch; break;
                    case T_SAVE: command(CMD_SAVE, 0, 0); break;
                    case T_MIRROR: command(CMD_MIRROR, 0, 0); break;
                    case T_PRESENT:
                    case T_EXIT: command(CMD_PRESENT, 0, 0); break;
                    case T_PREV: command(CMD_PREV, 0, 0); break;
                    case T_NEXT: command(CMD_NEXT, 0, 0); break;
                    case T_LASER: command(CMD_LASER, 0, 0); break;
                    case T_BLACK: command(CMD_BLACK, 0, 0); break;
                }
                performHapticFeedback(HapticFeedbackConstants.VIRTUAL_KEY);
            }
            invalidate();
            return true;
        }

        @Override
        public boolean onTouchEvent(MotionEvent e) {
            if (!isPen(e)) {
                fingers(e); // one finger or a palm does nothing: free palm rejection
                return true;
            }
            removeCallbacks(leave);
            switch (e.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    penOnBar = tapBar(e.getX(), e.getY());
                    if (!penOnBar) emitAll(e, IN_RANGE | CONTACT);
                    break;
                case MotionEvent.ACTION_MOVE:
                    if (!penOnBar) emitAll(e, IN_RANGE | CONTACT);
                    break;
                case MotionEvent.ACTION_UP:
                case MotionEvent.ACTION_CANCEL:
                    if (!penOnBar) emit(e, IN_RANGE, -1);
                    penOnBar = false;
                    dotContact = false;
                    invalidate();
                    break;
            }
            return true;
        }

        private void fingers(MotionEvent e) {
            int action = e.getActionMasked();
            if (action == MotionEvent.ACTION_DOWN) {
                tapBar(e.getX(), e.getY());
                gesture = 0;
                return;
            }
            if (action == MotionEvent.ACTION_UP || action == MotionEvent.ACTION_CANCEL
                    || action == MotionEvent.ACTION_POINTER_UP || e.getPointerCount() != 2 || !gestures) {
                gesture = 0;
                return;
            }
            float x = (e.getX(0) + e.getX(1)) / 2, y = (e.getY(0) + e.getY(1)) / 2;
            float span = (float) Math.hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1));
            if (action == MotionEvent.ACTION_POINTER_DOWN || gesture == 0) {
                gesture = 1;
                startX = lastX = x;
                startY = lastY = y;
                startSpan = lastSpan = span;
                return;
            }
            if (gesture == 1) { // decide once: pinch or pan, so a pinch doesn't also scroll
                if (Math.abs(span - startSpan) > 28 * dp) gesture = 3;
                else if (Math.hypot(x - startX, y - startY) > 14 * dp) gesture = 2;
                else return;
                lastX = x;
                lastY = y;
                lastSpan = span;
            }
            if (gesture == 2) {
                command(CMD_SCROLL, (x - lastX) / area.width(), (y - lastY) / area.height());
                lastX = x;
                lastY = y;
            } else if (span > lastSpan * 1.12f || span < lastSpan / 1.12f) {
                command(CMD_ZOOM, span > lastSpan ? 1 : -1, 0);
                lastSpan = span;
            }
        }

        @Override
        public boolean onHoverEvent(MotionEvent e) {
            if (!isPen(e)) return true;
            switch (e.getActionMasked()) {
                case MotionEvent.ACTION_HOVER_ENTER:
                case MotionEvent.ACTION_HOVER_MOVE:
                    if (bar.contains(e.getX(), e.getY())) { // over the toolbar the PC pen leaves
                        if (dotX >= 0) { removeCallbacks(leave); post(leave); }
                        break;
                    }
                    removeCallbacks(leave);
                    emitAll(e, IN_RANGE);
                    break;
                case MotionEvent.ACTION_HOVER_EXIT:
                    postDelayed(leave, 80);
                    break;
            }
            return true;
        }
    }
}
