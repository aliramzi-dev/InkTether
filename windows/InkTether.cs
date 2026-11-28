// InkTether for Windows - turns a Galaxy tablet or phone with S Pen (running the InkTether app)
// into a pen tablet over the USB cable or Wi-Fi.
// - keeps `adb reverse tcp:47800 tcp:47800` set on every plugged-in, authorized device
// - accepts the pad app's connection and replays S Pen input as a real Windows pen
//   (InjectSyntheticPointerInput: hover, pressure, side button as eraser, right click or undo)
// - maps the pad to a monitor, one window or a region; can mirror that part of the screen to the pad
// - pad toolbar shortcuts, two-finger scroll/zoom, presentation mode, pressure curve
// - a click-through ring follows the pen on screen; the main window mirrors it on a live map
// The USB connection itself is never changed: with the app closed it is an ordinary cable.
// Built with the .NET Framework csc (C# 5) - see build.cmd.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

static class App
{
    public const string Name = "InkTether";
    public const string Package = "com.inktether.pad";
    const int Port = 47800, BeaconPort = 47801, WifiPort = 47802;
    const int ProtocolVersion = 2;
    static readonly string[] AdbFiles = { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll" };

    public static string Dir;
    static string adb;
    public static Icon AppIcon;
    static NotifyIcon tray;
    static MainForm window;
    static Overlay ring;

    // Shared with the window; guarded by Gate. Version bumps whenever the window should redraw.
    public static readonly object Gate = new object();
    public static List<Device> Devices = new List<Device>();
    public static Session Active;
    public static int Version;

    public static volatile float PenX, PenY;    // 0..1 on the target
    public static volatile int PenState;        // 0 out of range, 1 hovering, 2 touching
    public static volatile bool PenEraser;

    // The part of the desktop the pad maps to (physical pixels); refreshed by the UI timer.
    static Rectangle target; // set in Main after SetProcessDPIAware: Screen caches the first sizes it reads
    public static IntPtr PickedWindow;
    public static Rectangle Target { get { lock (Gate) return target; } }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out RECT r, int size);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }

    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--selftest") { Environment.Exit(SelfTest.Run()); return; }

        bool first;
        var single = new Mutex(true, "InkTether.SingleInstance", out first);
        var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "InkTether.Show");
        if (!first) { showSignal.Set(); return; } // already running in the tray: bring its window up

        SetProcessDPIAware(); // screen bounds and injected coordinates in physical pixels
        Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
        Directory.CreateDirectory(Dir);
        foreach (var f in AdbFiles) Extract(f);
        adb = Path.Combine(Dir, "adb.exe");
        Settings.Load();
        target = ComputeTarget();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("InkTether.ico")) AppIcon = new Icon(s);
        ring = new Overlay();
        window = new MainForm();

        var menu = new ContextMenuStrip();
        menu.Items.Add("Open InkTether", null, delegate { ShowWindow(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate { tray.Visible = false; Application.Exit(); });
        tray = new NotifyIcon
        {
            Icon = new Icon(AppIcon, SystemInformation.SmallIconSize),
            Text = Name, ContextMenuStrip = menu, Visible = true
        };
        tray.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowWindow(); };

        new Thread(AdbLoop) { IsBackground = true }.Start();
        var usb = new TcpListener(IPAddress.Loopback, Port);
        usb.Start();
        new Thread(delegate() { AcceptLoop(usb); }) { IsBackground = true }.Start();
        new Thread(WifiLoop) { IsBackground = true }.Start();
        new Thread(delegate() { while (true) { showSignal.WaitOne(); window.BeginInvoke((Action)ShowWindow); } }) { IsBackground = true }.Start();

        int ticks = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 15 };
        timer.Tick += delegate
        {
            if (++ticks % 16 == 0) RefreshTarget(); // ~4 times a second: follows a moved or resized window
            var t = Target;
            ring.Follow(t.Left + (int)(PenX * (t.Width - 1)), t.Top + (int)(PenY * (t.Height - 1)),
                Settings.ShowRing ? PenState : 0, PenEraser);
        };
        timer.Start();

        if (Array.IndexOf(args, "--tray") < 0) ShowWindow();
        Application.Run();
        GC.KeepAlive(single);
    }

    static void ShowWindow()
    {
        var area = Screen.FromControl(window).WorkingArea;
        if (!window.Visible || !area.Contains(window.Bounds))
            window.Location = new Point(area.Left + Math.Max(0, (area.Width - window.Width) / 2),
                                        area.Top + Math.Max(0, (area.Height - window.Height) / 2));
        window.Show();
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
    }

    public static void Balloon(string text)
    {
        window.BeginInvoke((Action)delegate { tray.ShowBalloonTip(3000, Name, text, ToolTipIcon.None); });
    }

    public static void Changed()
    {
        lock (Gate) Version++;
    }

    static void Extract(string name)
    {
        using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
        {
            var path = Path.Combine(Dir, name);
            if (File.Exists(path) && new FileInfo(path).Length == src.Length) return;
            try { using (var dst = File.Create(path)) src.CopyTo(dst); }
            catch (IOException) { } // in use by a running adb server: the existing copy is fine
        }
    }

    // ---------- target: monitor, window or region ----------

    public static Rectangle MonitorBounds()
    {
        var screens = Screen.AllScreens;
        return screens[Math.Max(0, Math.Min(Settings.Monitor, screens.Length - 1))].Bounds;
    }

    static Rectangle ComputeTarget()
    {
        if (Settings.AreaMode == 1 && IsWindow(PickedWindow) && !IsIconic(PickedWindow))
        {
            RECT r;
            if (DwmGetWindowAttribute(PickedWindow, 9 /* extended frame bounds: no invisible border */, out r, 16) == 0
                && r.Right - r.Left > 40 && r.Bottom - r.Top > 40)
                return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }
        if (Settings.AreaMode == 2 && Settings.Region.Width > 40 && Settings.Region.Height > 40) return Settings.Region;
        return MonitorBounds();
    }

    /// <summary>Recomputes the target; tells the window and the pad when it changed.</summary>
    public static void RefreshTarget()
    {
        var t = ComputeTarget();
        bool changed;
        lock (Gate)
        {
            changed = t != target;
            if (changed) { target = t; Version++; }
        }
        if (changed) PushConfig();
    }

    /// <summary>Sends the current settings to the connected pad (off the UI thread: a slow pad must not freeze it).</summary>
    public static void PushConfig()
    {
        Session s;
        lock (Gate) s = Active;
        if (s != null) ThreadPool.QueueUserWorkItem(delegate { try { s.SendConfig(); } catch (Exception) { } });
    }

    static string Run(string args, int timeoutMs)
    {
        var psi = new ProcessStartInfo(adb, args)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        using (var p = Process.Start(psi))
        {
            var err = p.StandardError.ReadToEndAsync();
            string output = p.StandardOutput.ReadToEnd();
            p.WaitForExit(timeoutMs);
            return output + err.Result;
        }
    }

    static string Shell(string serial, string cmd)
    {
        return Run("-s " + serial + " shell " + cmd, 10000).Trim();
    }

    // ---------- USB side: find devices, keep the reverse tunnel on every authorized one ----------

    static void AdbLoop()
    {
        var known = new Dictionary<string, Device>();
        while (true)
        {
            try
            {
                var list = new List<Device>();
                foreach (var raw in Run("devices -l", 10000).Split('\n'))
                {
                    var parts = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 2 || raw.StartsWith("List of")) continue;
                    Device d;
                    if (!known.TryGetValue(parts[0], out d)) known[parts[0]] = d = new Device { Serial = parts[0] };
                    d.Authorized = parts[1] == "device";
                    foreach (var p in parts)
                        if (p.StartsWith("model:")) d.Model = p.Substring(6).Replace('_', '-');
                    if (d.Authorized && !d.Probed) Probe(d);
                    list.Add(d);
                }
                foreach (var serial in new List<string>(known.Keys))
                    if (!list.Exists(x => x.Serial == serial)) known.Remove(serial); // re-probe after replug
                lock (Gate)
                {
                    if (Device.Signature(list) != Device.Signature(Devices)) Version++;
                    Devices = list;
                }
            }
            catch (Exception) { } // adb hiccup: next round tries again
            Thread.Sleep(1500);
        }
    }

    static void Probe(Device d)
    {
        string name = Shell(d.Serial, "settings get global device_name");
        d.Name = name.Length > 0 && name != "null" ? name : d.Model;
        d.Tablet = Shell(d.Serial, "getprop ro.build.characteristics").Contains("tablet");
        d.AppInstalled = Shell(d.Serial, "pm path " + Package).Contains("package:");
        string r = Run("-s " + d.Serial + " reverse tcp:" + Port + " tcp:" + Port, 10000);
        d.Probed = r.IndexOf("error", StringComparison.OrdinalIgnoreCase) < 0;
        bool pending;
        lock (AirCmdPending) pending = AirCmdPending.Contains(d.Serial);
        if (pending) RestoreAirCommand(d.Serial);
    }

    public static void Install(Device d)
    {
        if (d.Busy) return;
        d.Busy = true;
        d.Note = null;
        Changed();
        new Thread(delegate()
        {
            try
            {
                Extract("InkTether.apk");
                string r = Run("-s " + d.Serial + " install -r \"" + Path.Combine(Dir, "InkTether.apk") + "\"", 180000);
                if (r.Contains("Success"))
                {
                    d.AppInstalled = true;
                    Shell(d.Serial, "am start -n " + Package + "/.MainActivity");
                }
                else d.Note = "Install failed: " + LastLine(r);
            }
            catch (Exception e) { d.Note = "Install failed: " + e.Message; }
            d.Busy = false;
            Changed();
        }) { IsBackground = true }.Start();
    }

    static string LastLine(string s)
    {
        var lines = s.Trim().Split('\n');
        var last = lines[lines.Length - 1].Trim();
        return last.Length > 70 ? last.Substring(0, 70) : last;
    }

    // ---------- Wi-Fi: a second listener plus a UDP beacon the pad listens for ----------

    static void WifiLoop()
    {
        TcpListener listener = null;
        using (var udp = new UdpClient { EnableBroadcast = true })
        {
            while (true)
            {
                if (Settings.Wifi)
                {
                    if (listener == null)
                    {
                        try
                        {
                            var l = new TcpListener(IPAddress.Any, WifiPort);
                            l.Start();
                            new Thread(delegate() { AcceptLoop(l); }) { IsBackground = true }.Start();
                            listener = l;
                        }
                        catch (SocketException) { } // port taken: try again next second
                    }
                    var beacon = Encoding.UTF8.GetBytes("INKT2|" + WifiPort + "|" + Environment.MachineName);
                    foreach (var to in Broadcasts())
                        try { udp.Send(beacon, beacon.Length, new IPEndPoint(to, BeaconPort)); }
                        catch (SocketException) { } // adapter went away
                }
                else if (listener != null)
                {
                    listener.Stop(); // ends its AcceptLoop; a session already running keeps going
                    listener = null;
                }
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>The broadcast address of every connected IPv4 network (255.255.255.255 only reaches one adapter).</summary>
    static List<IPAddress> Broadcasts()
    {
        var list = new List<IPAddress>();
        foreach (var a in LocalAddresses(true))
        {
            var ip = a.Key.GetAddressBytes();
            var mask = a.Value.GetAddressBytes();
            for (int i = 0; i < 4; i++) ip[i] = (byte)(ip[i] | ~mask[i]);
            list.Add(new IPAddress(ip));
        }
        return list;
    }

    /// <summary>IPv4 address and mask of every adapter that is up, skipping loopback.</summary>
    public static List<KeyValuePair<IPAddress, IPAddress>> LocalAddresses(bool withMask)
    {
        var list = new List<KeyValuePair<IPAddress, IPAddress>>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && (!withMask || ua.IPv4Mask != null)
                        && !ua.Address.ToString().StartsWith("169.254."))
                        list.Add(new KeyValuePair<IPAddress, IPAddress>(ua.Address, ua.IPv4Mask));
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    // ---------- Pen side: the first pad to connect owns the pen, others are told it is busy ----------

    static void AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient client;
            try { client = listener.AcceptTcpClient(); }
            catch (Exception) { return; } // listener stopped (Wi-Fi turned off)
            new Thread(delegate() { Handle(client); }) { IsBackground = true }.Start();
        }
    }

    static void Handle(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = 3000; // the pad sends a heartbeat every 500 ms
                var stream = client.GetStream();
                var remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                bool wifi = !IPAddress.IsLoopback(remote);
                string code;
                var session = ReadClientHello(stream, out code);
                session.Stream = stream;
                session.Wifi = wifi;

                if (session.ProtocolVersion < ProtocolVersion)
                {
                    // A pad from before Wi-Fi/toolbar can't read the new hello: point at the update button instead.
                    lock (Gate) foreach (var d in Devices) if (d.Title == session.Name) d.Note = "The app on the device is out of date. Click Update app.";
                    Changed();
                    return;
                }
                if (session.ProtocolVersion > ProtocolVersion) { WriteServerHello(stream, 3); return; }
                if (wifi && (!Settings.Wifi || code != Settings.Code))
                {
                    Thread.Sleep(1000); // slows down guessing the four digits
                    WriteServerHello(stream, 4);
                    return;
                }

                bool busy;
                lock (Gate)
                {
                    busy = Active != null;
                    if (!busy) { Active = session; Version++; }
                }
                WriteServerHello(stream, busy ? 2 : 1);
                if (busy) { Thread.Sleep(200); return; }
                var muted = wifi ? new List<string>() : MuteAirCommand(session.Name);
                try
                {
                    session.SendConfig();
                    new Thread(delegate() { MirrorLoop(session); }) { IsBackground = true }.Start();
                    if (!window.Visible) Balloon("Writing with " + session.Name);
                    Serve(session);
                }
                finally
                {
                    session.Alive = false;
                    PenState = 0;
                    lock (Gate) { Active = null; Version++; }
                    foreach (var serial in muted) RestoreAirCommand(serial);
                }
            }
            catch (Exception) { } // pad left the app, cable pulled, or heartbeat timed out
        }
    }

    // One UI opens Air Command when the S Pen button is pressed while hovering, and then the
    // button never reaches the pad app (Tab S7 ships with it on). Turn it off while the pad
    // owns the pen and put it back afterwards. The pad is matched to its adb serial by name.
    const string AirCmdKey = "air_cmd_with_pen_button";
    static readonly HashSet<string> AirCmdPending = new HashSet<string>(); // restore failed (cable pulled): retried on replug

    static List<string> MuteAirCommand(string padName)
    {
        var muted = new List<string>();
        List<Device> devices;
        lock (Gate) devices = Devices;
        foreach (var d in devices)
        {
            if (!d.Authorized || d.Title != padName) continue;
            try
            {
                if (Shell(d.Serial, "settings get system " + AirCmdKey) != "1") continue;
                Shell(d.Serial, "settings put system " + AirCmdKey + " 0");
                muted.Add(d.Serial);
            }
            catch (Exception) { } // adb hiccup: the button may open Air Command, nothing worse
        }
        return muted;
    }

    static void RestoreAirCommand(string serial)
    {
        string r;
        try { r = Shell(serial, "settings put system " + AirCmdKey + " 1"); }
        catch (Exception e) { r = "error: " + e.Message; }
        lock (AirCmdPending)
        {
            if (r.IndexOf("error", StringComparison.OrdinalIgnoreCase) >= 0) AirCmdPending.Add(serial);
            else AirCmdPending.Remove(serial);
        }
    }

    static Session ReadClientHello(Stream s, out string code)
    {
        var head = new byte[15];
        ReadFull(s, head);
        if (Encoding.ASCII.GetString(head, 0, 4) != "INKT") throw new InvalidDataException("not an InkTether pad");
        var name = new byte[BitConverter.ToUInt16(head, 13)];
        ReadFull(s, name);
        code = "";
        if (head[4] >= 2)
        {
            var len = new byte[2];
            ReadFull(s, len);
            var pin = new byte[BitConverter.ToUInt16(len, 0)];
            ReadFull(s, pin);
            code = Encoding.UTF8.GetString(pin);
        }
        return new Session
        {
            ProtocolVersion = head[4],
            DevW = BitConverter.ToInt32(head, 5), DevH = BitConverter.ToInt32(head, 9),
            Name = Encoding.UTF8.GetString(name)
        };
    }

    static void WriteServerHello(Stream s, int status)
    {
        var name = Encoding.UTF8.GetBytes(Environment.MachineName);
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(status);
        w.Write((ushort)name.Length); w.Write(name);
        s.Write(ms.ToArray(), 0, (int)ms.Length);
    }

    static void Serve(Session s)
    {
        using (var pen = new PenInjector())
        {
            var buf = new byte[13];
            int x = 0, y = 0;
            bool wasButton = false, presenting = false;
            var wheel = new PointF();
            try
            {
                while (true)
                {
                    ReadFull(s.Stream, buf);
                    var p = Packet.Parse(buf);
                    if (p.Heartbeat) continue;
                    if (p.Command != 0) { RunCommand(p, ref wheel); continue; }

                    var t = Target;
                    x = t.Left + (int)Math.Round(p.X * (t.Width - 1));
                    y = t.Top + (int)Math.Round(p.Y * (t.Height - 1));
                    bool pressed = p.Button && !wasButton;
                    wasButton = p.Button;
                    PenX = p.X; PenY = p.Y;

                    if (Settings.Presentation)
                    {
                        // the pen only points: the mouse cursor (PowerPoint's laser) follows it, the button turns slides
                        if (!presenting) { pen.Send(false, false, false, false, x, y, 0); presenting = true; }
                        if (p.InRange) Input.MoveTo(x, y);
                        if (pressed) Input.Tap(Input.VK_RIGHT);
                        PenEraser = false;
                        PenState = p.InRange ? 1 : 0;
                        continue;
                    }
                    presenting = false;

                    int action = Settings.ButtonAction;
                    bool erase = p.Erase || (p.Button && action <= Settings.WinEraser);
                    bool inverted = erase && action == Settings.WinEraser;
                    if (pressed && action == Settings.RightClick) Input.RightClick(x, y);
                    if (pressed && action == Settings.Undo) Input.Chord(Input.VK_CONTROL, 'Z');
                    pen.Send(p.InRange, p.Contact, erase && !inverted, inverted, x, y, Settings.Curve(p.Pressure));
                    PenEraser = erase;
                    PenState = p.Contact ? 2 : p.InRange ? 1 : 0;
                }
            }
            finally { pen.Send(false, false, false, false, x, y, 0); }
        }
    }

    static void RunCommand(Packet p, ref PointF wheel)
    {
        switch (p.Command)
        {
            case Packet.Undo: Input.Chord(Input.VK_CONTROL, 'Z'); break;
            case Packet.Redo: Input.Chord(Input.VK_CONTROL, 'Y'); break;
            case Packet.Save: Input.Chord(Input.VK_CONTROL, 'S'); break;
            case Packet.Mirror: Settings.Mirror = !Settings.Mirror; Settings.Save(); Changed(); PushConfig(); break;
            case Packet.Present: Settings.Presentation = !Settings.Presentation; Settings.Save(); Changed(); PushConfig(); break;
            case Packet.Next: Input.Tap(Input.VK_RIGHT); break;
            case Packet.Prev: Input.Tap(Input.VK_LEFT); break;
            case Packet.Laser: Input.Chord(Input.VK_CONTROL, 'L'); break;
            case Packet.Black: Input.Tap('B'); break;
            case Packet.Zoom: Input.Zoom(p.A > 0); break;
            case Packet.Scroll:
            {
                // natural scrolling: content follows the fingers. 120 wheel units per 40 px moved on the PC.
                var t = Target;
                wheel.X -= p.A * t.Width * 3;
                wheel.Y += p.B * t.Height * 3;
                int wx = (int)wheel.X, wy = (int)wheel.Y;
                wheel.X -= wx;
                wheel.Y -= wy;
                Input.Wheel(wx, wy);
                break;
            }
        }
    }

    /// <summary>Streams the target area as JPEG while mirroring is on (~15 fps).</summary>
    static void MirrorLoop(Session s)
    {
        var jpeg = Array.Find(ImageCodecInfo.GetImageEncoders(), c => c.MimeType == "image/jpeg");
        var quality = new EncoderParameters(1);
        quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L);
        var ms = new MemoryStream();
        while (s.Alive)
        {
            if (!Settings.Mirror) { Thread.Sleep(200); continue; }
            var clock = Stopwatch.StartNew();
            try
            {
                var t = Target;
                using (var shot = new Bitmap(t.Width, t.Height, PixelFormat.Format24bppRgb))
                {
                    using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(t.Location, Point.Empty, t.Size);
                    // ponytail: fixed 1280 px long side and q60; raise both if USB 3 and a fast PC allow
                    float k = Math.Min(1f, 1280f / Math.Max(t.Width, t.Height));
                    ms.SetLength(0);
                    if (k < 1)
                        using (var small = new Bitmap(shot, Math.Max(1, (int)(t.Width * k)), Math.Max(1, (int)(t.Height * k))))
                            small.Save(ms, jpeg, quality);
                    else shot.Save(ms, jpeg, quality);
                }
                s.Send(2, ms.GetBuffer(), (int)ms.Length);
            }
            catch (Exception)
            {
                if (!s.Alive) return;
                Thread.Sleep(500); // CopyFromScreen fails on the secure desktop (UAC, lock screen)
            }
            int wait = 66 - (int)clock.ElapsedMilliseconds;
            if (wait > 0) Thread.Sleep(wait);
        }
    }

    static void ReadFull(Stream s, byte[] buf)
    {
        for (int got = 0; got < buf.Length; )
        {
            int n = s.Read(buf, got, buf.Length - got);
            if (n <= 0) throw new EndOfStreamException();
            got += n;
        }
    }
}

sealed class Device
{
    public string Serial, Name, Model;
    public volatile string Note;
    public bool Authorized, Probed, Tablet, AppInstalled;
    public volatile bool Busy;

    public string Title { get { return Name ?? Model ?? "Android device"; } }

    public static string Signature(List<Device> list)
    {
        var sb = new StringBuilder();
        foreach (var d in list) sb.Append(d.Serial).Append(d.Authorized).Append(d.Name).Append(d.AppInstalled).Append('|');
        return sb.ToString();
    }
}

sealed class Session
{
    public string Name;
    public int DevW, DevH, ProtocolVersion;
    public bool Wifi;
    public volatile bool Alive = true;
    public Stream Stream;
    readonly object writeLock = new object();

    /// <summary>PC -> pad message: u8 type, i32 length, body.</summary>
    public void Send(byte type, byte[] body, int length)
    {
        var head = new byte[5];
        head[0] = type;
        BitConverter.GetBytes(length).CopyTo(head, 1);
        lock (writeLock)
        {
            Stream.Write(head, 0, 5);
            Stream.Write(body, 0, length);
        }
    }

    public void SendConfig()
    {
        var t = App.Target;
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(t.Width); w.Write(t.Height);
        w.Write(Settings.ButtonAction);
        w.Write((byte)(Settings.Mirror ? 1 : 0));
        w.Write((byte)(Settings.Presentation ? 1 : 0));
        w.Write((byte)(Settings.Gestures ? 1 : 0));
        Send(1, ms.ToArray(), (int)ms.Length);
    }
}

static class Settings
{
    // what the S Pen side button does
    public const int Eraser = 0, WinEraser = 1, RightClick = 2, Undo = 3;
    public static volatile int ButtonAction = Eraser;
    public static volatile int Pressure = 1;   // 0 soft, 1 normal, 2 firm
    public static volatile int Monitor;        // index into Screen.AllScreens
    public static volatile int AreaMode;       // 0 whole monitor, 1 one window, 2 a region
    public static Rectangle Region;            // AreaMode 2, physical pixels
    public static volatile bool ShowRing = true, Mirror, Presentation, Gestures = true, Wifi;
    public static string Code;                 // Wi-Fi pairing code, made once
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    static string FilePath { get { return Path.Combine(App.Dir, "settings.ini"); } }

    public static void Load()
    {
        try
        {
            foreach (var line in File.ReadAllLines(FilePath))
            {
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string k = line.Substring(0, eq), v = line.Substring(eq + 1);
                int n;
                int.TryParse(v, out n);
                switch (k)
                {
                    case "button": ButtonAction = v == "right" ? RightClick : v == "eraser" ? Eraser : Math.Max(0, Math.Min(3, n)); break;
                    case "pressure": Pressure = Math.Max(0, Math.Min(2, n)); break;
                    case "monitor": Monitor = Math.Max(0, n); break;
                    case "area": AreaMode = n == 2 ? 2 : 0; break; // a picked window doesn't survive a restart
                    case "region":
                        var p = v.Split(',');
                        int x, y, w, h;
                        if (p.Length == 4 && int.TryParse(p[0], out x) && int.TryParse(p[1], out y) && int.TryParse(p[2], out w) && int.TryParse(p[3], out h))
                            Region = new Rectangle(x, y, w, h);
                        break;
                    case "ring": ShowRing = v != "0"; break;
                    case "mirror": Mirror = v == "1"; break;
                    case "present": Presentation = v == "1"; break;
                    case "gestures": Gestures = v != "0"; break;
                    case "wifi": Wifi = v == "1"; break;
                    case "code": if (v.Length == 4) Code = v; break;
                }
            }
        }
        catch (IOException) { } // first run: defaults
        if (Code == null)
        {
            Code = new Random().Next(1000, 10000).ToString();
            Save();
        }
    }

    public static void Save()
    {
        try
        {
            File.WriteAllLines(FilePath, new[]
            {
                "button=" + ButtonAction, "pressure=" + Pressure, "monitor=" + Monitor, "area=" + AreaMode,
                "region=" + Region.X + "," + Region.Y + "," + Region.Width + "," + Region.Height,
                "ring=" + (ShowRing ? 1 : 0), "mirror=" + (Mirror ? 1 : 0), "present=" + (Presentation ? 1 : 0),
                "gestures=" + (Gestures ? 1 : 0), "wifi=" + (Wifi ? 1 : 0), "code=" + Code
            });
        }
        catch (IOException) { }
    }

    /// <summary>Pressure curve: soft reaches full ink with a light touch, firm needs a heavy one.</summary>
    public static float Curve(float p)
    {
        double gamma = Pressure == 0 ? 0.6 : Pressure == 2 ? 1.7 : 1.0;
        return (float)Math.Pow(p, gamma);
    }

    public static bool StartWithWindows
    {
        get { using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(App.Name) != null; }
        set
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (value) k.SetValue(App.Name, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(App.Name, false);
            }
        }
    }
}

struct Packet
{
    public const int Undo = 1, Redo = 2, Save = 3, Mirror = 4, Present = 5, Scroll = 6, Zoom = 7,
        Next = 8, Prev = 9, Laser = 10, Black = 11;

    public bool InRange, Contact, Button, Erase, Heartbeat;
    public int Command;
    public float X, Y, Pressure, A, B;

    public static Packet Parse(byte[] b)
    {
        var p = new Packet();
        p.Heartbeat = (b[0] & 0x80) != 0;
        if ((b[0] & 0x40) != 0)
        {
            // toolbar or gesture command: u8 0x40, u8 command, f32 a, f32 b
            p.Command = b[1];
            p.A = Finite(BitConverter.ToSingle(b, 2));
            p.B = Finite(BitConverter.ToSingle(b, 6));
            return p;
        }
        p.InRange = (b[0] & 1) != 0;
        p.Contact = (b[0] & 2) != 0;
        p.Button = (b[0] & 4) != 0;
        p.Erase = (b[0] & 8) != 0;
        p.X = Clamp(BitConverter.ToSingle(b, 1));
        p.Y = Clamp(BitConverter.ToSingle(b, 5));
        p.Pressure = Clamp(BitConverter.ToSingle(b, 9));
        return p;
    }

    static float Clamp(float v) { return float.IsNaN(v) || v < 0 ? 0 : v > 1 ? 1 : v; }
    static float Finite(float v) { return float.IsNaN(v) || float.IsInfinity(v) ? 0 : Math.Max(-1, Math.Min(1, v)); }
}

/// <summary>Keyboard and mouse shortcuts sent to whatever window is in front.</summary>
static class Input
{
    public const byte VK_CONTROL = 0x11, VK_LEFT = 0x25, VK_RIGHT = 0x27;
    const uint KEYUP = 0x2, RIGHTDOWN = 0x8, RIGHTUP = 0x10, WHEEL = 0x800, HWHEEL = 0x1000;
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, int data, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);

    public static void Tap(int vk)
    {
        keybd_event((byte)vk, 0, 0, UIntPtr.Zero);
        keybd_event((byte)vk, 0, KEYUP, UIntPtr.Zero);
    }

    public static void Chord(byte modifier, char key)
    {
        keybd_event(modifier, 0, 0, UIntPtr.Zero);
        Tap(key);
        keybd_event(modifier, 0, KEYUP, UIntPtr.Zero);
    }

    public static void MoveTo(int x, int y) { SetCursorPos(x, y); }

    public static void RightClick(int x, int y)
    {
        SetCursorPos(x, y);
        mouse_event(RIGHTDOWN, 0, 0, 0, UIntPtr.Zero);
        mouse_event(RIGHTUP, 0, 0, 0, UIntPtr.Zero);
    }

    public static void Wheel(int horizontal, int vertical)
    {
        if (vertical != 0) mouse_event(WHEEL, 0, 0, vertical, UIntPtr.Zero);
        if (horizontal != 0) mouse_event(HWHEEL, 0, 0, horizontal, UIntPtr.Zero);
    }

    public static void Zoom(bool zoomIn)
    {
        keybd_event(VK_CONTROL, 0, 0, UIntPtr.Zero);
        mouse_event(WHEEL, 0, 0, zoomIn ? 120 : -120, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0, KEYUP, UIntPtr.Zero);
    }
}

/// <summary>Synthetic Windows pen (Win10 1809+). Turns in-range/contact states into pointer frames.</summary>
sealed class PenInjector : IDisposable
{
    const int PT_PEN = 3, POINTER_FEEDBACK_DEFAULT = 1;
    const uint INRANGE = 0x2, INCONTACT = 0x4, DOWN = 0x10000, UPDATE = 0x20000, UP = 0x40000;
    public const uint PEN_FLAG_BARREL = 0x1, PEN_FLAG_INVERTED = 0x2, PEN_FLAG_ERASER = 0x4;
    const uint PEN_MASK_PRESSURE = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_INFO
    {
        public int pointerType; public uint pointerId, frameId, pointerFlags;
        public IntPtr sourceDevice, hwndTarget;
        public int ptPixelX, ptPixelY, ptHimetricX, ptHimetricY, ptPixelRawX, ptPixelRawY, ptHimetricRawX, ptHimetricRawY;
        public uint dwTime, historyCount; public int InputData; public uint dwKeyStates;
        public ulong PerformanceCount; public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags, penMask, pressure, rotation; public int tiltX, tiltY;
    }

    // x64 layout: type (4) + pad (4) + union of POINTER_TOUCH_INFO (144, the larger) / POINTER_PEN_INFO (120).
    [StructLayout(LayoutKind.Explicit, Size = 152)]
    struct POINTER_TYPE_INFO
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public POINTER_PEN_INFO pen;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr CreateSyntheticPointerDevice(int type, uint maxCount, int mode);
    [DllImport("user32.dll", SetLastError = true)] static extern bool InjectSyntheticPointerInput(IntPtr dev, [In] POINTER_TYPE_INFO[] info, uint count);
    [DllImport("user32.dll")] static extern void DestroySyntheticPointerDevice(IntPtr dev);

    public static int SizeOfPointerInfo { get { return Marshal.SizeOf(typeof(POINTER_INFO)); } }
    public static int SizeOfPenInfo { get { return Marshal.SizeOf(typeof(POINTER_PEN_INFO)); } }
    public static int SizeOfTypeInfo { get { return Marshal.SizeOf(typeof(POINTER_TYPE_INFO)); } }

    readonly IntPtr dev;
    readonly POINTER_TYPE_INFO[] frame = new POINTER_TYPE_INFO[1];
    bool wasInRange, wasContact, eraserEnd;
    public readonly List<string> Log; // frames sent, for the self-test

    public PenInjector() : this(false) { }

    public PenInjector(bool dryRun)
    {
        if (dryRun) { Log = new List<string>(); return; }
        dev = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
        if (dev == IntPtr.Zero) throw new Win32Exception();
    }

    /// <param name="barrel">Side button held: Samsung Notes erases with it, most other apps treat it as right click.</param>
    /// <param name="eraser">Eraser end (inverted pen), like a Surface Pen: OneNote, Krita, Photoshop erase with it.</param>
    public void Send(bool inRange, bool contact, bool barrel, bool eraser, int x, int y, float pressure)
    {
        if (contact) inRange = true;
        // Windows only lets the pen flip ends while it is away from the screen, so a change of
        // tool leaves range first and re-enters as the other end. Mid-stroke the tool is kept.
        if (!wasContact && eraser != eraserEnd)
        {
            if (wasInRange) { Inject(UPDATE, false, x, y, 0); wasInRange = false; }
            eraserEnd = eraser;
        }
        if (eraserEnd) barrel = false;
        if (inRange && !wasInRange && contact) Inject(INRANGE | UPDATE, barrel, x, y, 0); // arrive before touching
        if (wasContact && !contact) Inject(INRANGE | UP, barrel, x, y, 0);
        if (contact) Inject(INRANGE | INCONTACT | (wasContact ? UPDATE : DOWN), barrel, x, y, pressure);
        else if (inRange) Inject(INRANGE | UPDATE, barrel, x, y, 0);
        else if (wasInRange) Inject(UPDATE, false, x, y, 0); // pen left the hover range
        wasInRange = inRange;
        wasContact = contact;
    }

    void Inject(uint flags, bool barrel, int x, int y, float pressure)
    {
        uint penFlags = eraserEnd ? PEN_FLAG_INVERTED | ((flags & INCONTACT) != 0 ? PEN_FLAG_ERASER : 0)
                      : barrel ? PEN_FLAG_BARREL : 0;
        if (Log != null) { Log.Add(Name(flags) + (penFlags != 0 ? "/" + penFlags : "")); return; }
        frame[0].type = PT_PEN;
        frame[0].pen.pointerInfo.pointerType = PT_PEN;
        frame[0].pen.pointerInfo.pointerFlags = flags;
        frame[0].pen.pointerInfo.ptPixelX = x;
        frame[0].pen.pointerInfo.ptPixelY = y;
        frame[0].pen.penFlags = penFlags;
        frame[0].pen.penMask = PEN_MASK_PRESSURE;
        frame[0].pen.pressure = (uint)(pressure * 1024);
        InjectSyntheticPointerInput(dev, frame, 1); // a rejected frame is dropped; the next one recovers
    }

    static string Name(uint f)
    {
        if ((f & DOWN) != 0) return "down";
        if ((f & UP) != 0) return "lift";
        if ((f & INCONTACT) != 0) return "drag";
        return (f & INRANGE) != 0 ? "hover" : "leave";
    }

    public void Dispose() { if (dev != IntPtr.Zero) DestroySyntheticPointerDevice(dev); }
}

/// <summary>`InkTether.exe --selftest`: struct layout, packet parsing, pen state transitions, pressure curve.</summary>
static class SelfTest
{
    static int failures;

    public static int Run()
    {
        Check(PenInjector.SizeOfPointerInfo == 96, "POINTER_INFO is 96 bytes");
        Check(PenInjector.SizeOfPenInfo == 120, "POINTER_PEN_INFO is 120 bytes");
        Check(PenInjector.SizeOfTypeInfo == 152, "POINTER_TYPE_INFO is 152 bytes");

        var b = new byte[13];
        b[0] = 1 | 2 | 4 | 8;
        BitConverter.GetBytes(0.25f).CopyTo(b, 1);
        BitConverter.GetBytes(2f).CopyTo(b, 5);
        BitConverter.GetBytes(float.NaN).CopyTo(b, 9);
        var p = Packet.Parse(b);
        Check(p.InRange && p.Contact && p.Button && p.Erase && !p.Heartbeat && p.Command == 0, "packet flags");
        Check(p.X == 0.25f && p.Y == 1f && p.Pressure == 0f, "packet values clamped");

        b = new byte[13];
        b[0] = 0x40; b[1] = Packet.Scroll;
        BitConverter.GetBytes(-0.5f).CopyTo(b, 2);
        BitConverter.GetBytes(float.PositiveInfinity).CopyTo(b, 6);
        p = Packet.Parse(b);
        Check(p.Command == Packet.Scroll && p.A == -0.5f && p.B == 0 && !p.InRange, "command packet");

        Settings.Pressure = 0;
        Check(Settings.Curve(0.25f) > 0.25f, "soft curve inks harder");
        Settings.Pressure = 2;
        Check(Settings.Curve(0.25f) < 0.25f, "firm curve inks lighter");
        Settings.Pressure = 1;
        Check(Settings.Curve(0.25f) == 0.25f && Settings.Curve(1f) == 1f, "normal curve is linear");

        var pen = new PenInjector(true);
        pen.Send(true, false, false, false, 0, 0, 0);   // hover in
        pen.Send(true, true, false, false, 0, 0, .5f);  // touch
        pen.Send(true, true, false, false, 1, 1, .5f);  // drag
        pen.Send(true, false, false, false, 1, 1, 0);   // lift
        pen.Send(false, false, false, false, 1, 1, 0);  // leave
        pen.Send(false, false, false, false, 1, 1, 0);  // nothing more
        pen.Send(false, true, false, false, 2, 2, 1);   // touch straight from out of range
        pen.Send(false, false, false, false, 2, 2, 0);  // cable pulled mid-stroke
        Expect(pen, "hover,down,drag,lift,hover,leave,hover,down,lift,leave");

        pen = new PenInjector(true);
        pen.Send(true, false, false, false, 0, 0, 0);   // hovering as the pen tip
        pen.Send(true, false, false, true, 0, 0, 0);    // Windows-eraser mode: flip to the eraser end
        pen.Send(true, true, false, true, 0, 0, 1);     // erase
        pen.Send(true, true, false, false, 0, 0, 1);    // button released mid-stroke: still erasing
        pen.Send(true, false, false, false, 0, 0, 0);   // lift as eraser
        pen.Send(true, false, false, false, 0, 0, 0);   // back to the tip
        pen.Send(true, true, true, false, 0, 0, 1);     // Samsung Notes eraser: barrel, no flip
        Expect(pen, "hover,leave,hover/2,down/6,drag/6,lift/2,hover/2,leave/2,hover,down/1");

        Console.WriteLine(failures == 0 ? "selftest OK" : failures + " selftest failure(s)");
        return failures;
    }

    static void Expect(PenInjector pen, string frames)
    {
        string got = string.Join(",", pen.Log);
        Check(got == frames, "pen frames: expected " + frames + " got " + got);
    }

    static void Check(bool ok, string what)
    {
        if (!ok) { failures++; Console.WriteLine("FAIL: " + what); }
    }
}

/// <summary>Click-through, never-focused ring that follows the pen: blue hovering, red writing, amber erasing.</summary>
sealed class Overlay : Form
{
    const int Diameter = 44;
    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    const uint SWP_NOSIZE = 0x1, SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    int state = -1, lastX = int.MinValue, lastY;
    bool eraser;

    public Overlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        Bounds = new Rectangle(-100, -100, Diameter, Diameter);
        CreateHandle();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8 | 0x8000000; // layered, transparent, toolwindow, topmost, noactivate
            return cp;
        }
    }

    public void Follow(int x, int y, int newState, bool newEraser)
    {
        if (newState == 0) { if (Visible) Hide(); state = 0; return; }
        if (newState != state || newEraser != eraser) { state = newState; eraser = newEraser; Invalidate(); }
        if (!Visible || x != lastX || y != lastY)
        {
            SetWindowPos(Handle, HWND_TOPMOST, x - Diameter / 2, y - Diameter / 2, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            if (!Visible) Visible = true;
            lastX = x; lastY = y;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var color = eraser ? Ui.Eraser : state == 2 ? Ui.Touch : Ui.Hover;
        using (var pen = new Pen(color, 3))
        {
            if (eraser) e.Graphics.DrawRectangle(pen, 4, 4, Diameter - 9, Diameter - 9);
            else e.Graphics.DrawEllipse(pen, 3, 3, Diameter - 7, Diameter - 7);
        }
    }
}

/// <summary>Full-desktop dimmed layer: drag a rectangle to choose the pen's region. Esc cancels.</summary>
sealed class RegionPicker : Form
{
    Point start;
    Rectangle sel;
    bool dragging;
    public Rectangle Result;

    public RegionPicker()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = SystemInformation.VirtualScreen;
        TopMost = true;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        Opacity = 0.45;
        DoubleBuffered = true;
        Cursor = Cursors.Cross;
        KeyPreview = true;
    }

    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); }

    protected override void OnMouseDown(MouseEventArgs e) { start = e.Location; dragging = true; }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging) return;
        sel = Rectangle.FromLTRB(Math.Min(start.X, e.X), Math.Min(start.Y, e.Y), Math.Max(start.X, e.X), Math.Max(start.Y, e.Y));
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        dragging = false;
        if (sel.Width < 40 || sel.Height < 40) return; // a click, not a drag: keep picking
        Result = new Rectangle(sel.X + Left, sel.Y + Top, sel.Width, sel.Height);
        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var f = new Font("Segoe UI", 20, GraphicsUnit.Pixel))
        using (var sf = new StringFormat { Alignment = StringAlignment.Center })
            g.DrawString("Drag to select the pen area  \u00b7  Esc to cancel", f, Brushes.White,
                new RectangleF(0, 40, ClientSize.Width, 40), sf);
        if (sel.Width <= 0) return;
        using (var b = new SolidBrush(Color.FromArgb(255, 70, 90, 140))) g.FillRectangle(b, sel);
        using (var p = new Pen(Ui.Ink, 3)) g.DrawRectangle(p, sel);
    }
}

static class Ui
{
    public static readonly Color Base = Hex(0x1B2230), Surface = Hex(0x222B3B), Raised = Hex(0x2C3649), Line = Hex(0x36435A),
        Text = Hex(0xE6EAF2), Muted = Hex(0x8A94A8), Ink = Hex(0x5B8CFF), Ok = Hex(0x3CCB9C),
        Hover = Hex(0x36B9E0), Touch = Hex(0xF0523D), Eraser = Hex(0xF2B33D);

    public static Color Hex(int v) { return Color.FromArgb(255, (v >> 16) & 255, (v >> 8) & 255, v & 255); }

    public static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void Fill(Graphics g, Color c, RectangleF r, float rad)
    {
        using (var b = new SolidBrush(c)) using (var p = Round(r, rad)) g.FillPath(b, p);
    }

    public static void Stroke(Graphics g, Color c, float w, RectangleF r, float rad, bool dashed)
    {
        using (var pen = new Pen(c, w)) using (var p = Round(r, rad))
        {
            if (dashed) pen.DashPattern = new[] { 3f, 3f };
            g.DrawPath(pen, p);
        }
    }

    public static RectangleF Fit(float aspect, RectangleF box)
    {
        float w = box.Width, h = w / aspect;
        if (h > box.Height) { h = box.Height; w = h * aspect; }
        return new RectangleF(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
    }
}

/// <summary>
/// The main window, drawn by hand in logical 96-dpi units (scaled to the screen's DPI).
/// Left-to-right layout: the tether map and devices on the left, settings on the right.
/// </summary>
sealed class MainForm : Form
{
    const float W = 1080, H = 724, M = 24, Split = 532; // main column M..Split-8, settings column Split+8..W-M
    const float MainL = M, MainR = Split - 8, SetL = Split + 8, SetR = W - M;
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr h, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int max);

    static readonly string[] ButtonNames = { "Eraser", "Windows eraser", "Right click", "Undo" };
    static readonly string[] ButtonHints =
    {
        "Like Samsung Notes on the tablet; use with Samsung Notes for Windows",
        "The Windows pen eraser end; use with OneNote, Krita, Photoshop and Whiteboard",
        "Opens the right-click menu where the pen is",
        "Each button press sends Ctrl+Z",
    };

    readonly float scale;
    readonly Font brand, body, bodyBold, small, section;
    readonly StringFormat left, center;
    readonly List<KeyValuePair<RectangleF, Action>> hits = new List<KeyValuePair<RectangleF, Action>>();
    int drawnVersion = -1, drawnPen = -1;
    float drawnX, drawnY;
    bool trayHintShown;
    readonly System.Windows.Forms.Timer picker = new System.Windows.Forms.Timer { Interval = 100 };
    DateTime pickUntil;

    public MainForm()
    {
        Text = "InkTether";
        Icon = App.AppIcon;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Ui.Base;
        DoubleBuffered = true;
        using (var g = CreateGraphics()) scale = g.DpiX / 96f;
        ClientSize = new Size((int)(W * scale), (int)(H * scale));

        brand = new Font("Segoe UI Semibold", 21, GraphicsUnit.Pixel);
        body = new Font("Segoe UI", 14, GraphicsUnit.Pixel);
        bodyBold = new Font("Segoe UI Semibold", 14.5f, GraphicsUnit.Pixel);
        small = new Font("Segoe UI", 12.5f, GraphicsUnit.Pixel);
        section = new Font("Segoe UI Semibold", 13, GraphicsUnit.Pixel);
        left = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center };
        center = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        var timer = new System.Windows.Forms.Timer { Interval = 33 };
        timer.Tick += delegate { if (Visible && WindowState != FormWindowState.Minimized && Dirty()) Invalidate(); };
        timer.Start();
        picker.Tick += delegate { PickTick(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        DwmSetWindowAttribute(Handle, 20, ref dark, 4); // dark title bar (Windows 10 2004+ / 11)
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true; // closing the window keeps the pen working from the tray
            Hide();
            if (!trayHintShown)
            {
                trayHintShown = true;
                App.Balloon("InkTether keeps running in the background. To quit, right-click its tray icon.");
            }
        }
        base.OnFormClosing(e);
    }

    bool Dirty()
    {
        int v;
        lock (App.Gate) v = App.Version;
        int pen = App.PenState + (App.PenEraser ? 10 : 0);
        return v != drawnVersion || pen != drawnPen || (pen != 0 && (App.PenX != drawnX || App.PenY != drawnY));
    }

    // ---- choosing a window: the next window brought to the front becomes the target ----

    void StartPick()
    {
        pickUntil = DateTime.Now.AddSeconds(10);
        WindowState = FormWindowState.Minimized;
        App.Balloon("Click the window you want the pen limited to (10 seconds).");
        picker.Start();
    }

    void PickTick()
    {
        var h = GetAncestor(GetForegroundWindow(), 2 /* GA_ROOT */);
        var cls = new StringBuilder(64);
        if (h != IntPtr.Zero) GetClassName(h, cls, 64);
        string c = cls.ToString();
        bool chosen = h != IntPtr.Zero && h != Handle && c != "Shell_TrayWnd" && c != "Progman" && c != "WorkerW"
                      && c != "Windows.UI.Core.CoreWindow"; // the Start menu and search
        if (!chosen && DateTime.Now < pickUntil) return;
        picker.Stop();
        if (chosen)
        {
            App.PickedWindow = h;
            Settings.AreaMode = 1;
            Settings.Save();
        }
        App.RefreshTarget();
        App.Changed();
        WindowState = FormWindowState.Normal;
    }

    void PickRegion()
    {
        using (var p = new RegionPicker())
        {
            if (p.ShowDialog(this) != DialogResult.OK) return;
            Settings.Region = p.Result;
            Settings.AreaMode = 2;
            Settings.Save();
        }
        App.RefreshTarget();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.ScaleTransform(scale, scale);
        hits.Clear();

        List<Device> devices;
        Session active;
        lock (App.Gate)
        {
            devices = new List<Device>(App.Devices);
            active = App.Active;
            drawnVersion = App.Version;
        }
        drawnPen = App.PenState + (App.PenEraser ? 10 : 0);
        drawnX = App.PenX;
        drawnY = App.PenY;

        DrawHeader(g, devices, active);
        DrawMap(g, new RectangleF(MainL, 72, MainR - MainL, 268), devices, active);
        DrawDevices(g, 356, devices, active);
        DrawSettings(g, 64);
    }

    // ---- header: brand on the left, overall status pill on the right ----

    void DrawHeader(Graphics g, List<Device> devices, Session active)
    {
        using (var ico = new Icon(App.AppIcon, 32, 32)) g.DrawIcon(ico, new Rectangle((int)M, 20, 30, 30));
        LeftText(g, "InkTether", brand, Ui.Text, M + 42, 35);

        string text;
        Color dot;
        if (active != null) { text = (Settings.Presentation ? "Presenting with " : "Writing with ") + active.Name + (active.Wifi ? " (Wi-Fi)" : ""); dot = Settings.Presentation ? Ui.Eraser : Ui.Ink; }
        else if (devices.Exists(d => d.Authorized)) { text = "Ready. Open the InkTether app on the device"; dot = Ui.Ok; }
        else if (devices.Count > 0) { text = "Allow USB debugging on the device"; dot = Ui.Eraser; }
        else if (Settings.Wifi) { text = "Waiting for a Wi-Fi connection"; dot = Ui.Ok; }
        else { text = "No device connected"; dot = Ui.Muted; }
        float tw = g.MeasureString(text, small).Width;
        var pill = new RectangleF(W - M - (tw + 36), 21, tw + 36, 28);
        Ui.Fill(g, Ui.Surface, pill, 14);
        using (var b = new SolidBrush(dot)) g.FillEllipse(b, pill.X + 12, pill.Y + 10, 8, 8);
        LeftText(g, text, small, Ui.Text, pill.X + 28, pill.Y + 14);
    }

    // ---- the tether map: the device and the target joined by the cable, pen shown on both ----

    void DrawMap(Graphics g, RectangleF r, List<Device> devices, Session active)
    {
        Ui.Fill(g, Ui.Surface, r, 14);
        var target = App.Target;
        float targetAspect = (float)target.Width / target.Height;
        Device shown = devices.Find(d => active != null && d.Title == active.Name)
                       ?? devices.Find(d => d.Authorized) ?? (devices.Count > 0 ? devices[0] : null);
        bool writing = active != null;
        bool linked = writing || (shown != null && shown.Authorized);

        float devAspect = writing && active.DevH > 0 ? (float)active.DevW / active.DevH
                        : shown != null && !shown.Tablet ? 2.17f : 1.6f;
        var dev = Ui.Fit(devAspect, new RectangleF(r.Left + 28, r.Top + 44, r.Width * 0.4f, 140));
        var mon = Ui.Fit(targetAspect, new RectangleF(r.Right - 28 - r.Width * 0.42f, r.Top + 34, r.Width * 0.42f, 150));

        // cable (or radio waves over Wi-Fi) from the device to the PC
        var a = new PointF(dev.Right + 4, dev.Top + dev.Height / 2);
        var z = new PointF(mon.Left - 4, mon.Bottom - 18);
        using (var cable = new Pen(writing ? Ui.Ink : linked ? Ui.Muted : Ui.Line, writing ? 3.5f : 2.5f))
        {
            if (!writing || active.Wifi) cable.DashPattern = new[] { 2.5f, 2.5f };
            cable.StartCap = cable.EndCap = LineCap.Round;
            g.DrawBezier(cable, a, new PointF(a.X + 70, a.Y + 100), new PointF(z.X - 60, z.Y + 70), z);
        }
        Ui.Fill(g, writing ? Ui.Ink : Ui.Line, new RectangleF(a.X - 2, a.Y - 5, 8, 10), 2);
        Ui.Fill(g, writing ? Ui.Ink : Ui.Line, new RectangleF(z.X - 6, z.Y - 5, 8, 10), 2);

        // the device: body, screen, and the drawing area that matches the target
        if (shown != null || writing)
        {
            Ui.Fill(g, Ui.Raised, dev, 12);
            Ui.Stroke(g, Ui.Line, 1.5f, dev, 12, false);
        }
        else Ui.Stroke(g, Ui.Line, 1.5f, dev, 12, true);
        var devScreen = RectangleF.Inflate(dev, -7, -7);
        if (shown != null || writing) Ui.Fill(g, Ui.Base, devScreen, 6);
        var devArea = Ui.Fit(targetAspect, devScreen);
        if (writing) CropMarks(g, devArea, Settings.Presentation ? Ui.Eraser : Ui.Ink);

        // the PC side: a monitor, with the mapped part shaded when it is a window or region
        Ui.Fill(g, Ui.Raised, mon, 8);
        Ui.Stroke(g, Ui.Line, 1.5f, mon, 8, false);
        var monScreen = RectangleF.Inflate(mon, -6, -6);
        Ui.Fill(g, Ui.Base, monScreen, 4);
        Ui.Fill(g, Ui.Raised, new RectangleF(mon.X + mon.Width / 2 - 12, mon.Bottom, 24, 16), 0);
        Ui.Fill(g, Ui.Raised, new RectangleF(mon.X + mon.Width / 2 - 52, mon.Bottom + 15, 104, 6), 3);

        if (writing && App.PenState != 0)
        {
            PenMark(g, devArea);
            PenMark(g, monScreen);
        }

        string devCaption = writing ? active.Name : shown != null ? shown.Title : "No device connected";
        Center(g, devCaption, body, shown != null || writing ? Ui.Text : Ui.Muted, dev.X + dev.Width / 2, r.Bottom - 28);
        string[] areaNames = { "Entire monitor", "One window", "Selected region" };
        Center(g, target.Width + "\u00d7" + target.Height + "   " + areaNames[Settings.AreaMode], body, Ui.Muted, mon.X + mon.Width / 2, r.Bottom - 28);
    }

    void CropMarks(Graphics g, RectangleF r, Color color)
    {
        using (var p = new Pen(color, 2))
        {
            float m = 9;
            g.DrawLines(p, new[] { new PointF(r.Left, r.Top + m), new PointF(r.Left, r.Top), new PointF(r.Left + m, r.Top) });
            g.DrawLines(p, new[] { new PointF(r.Right - m, r.Top), new PointF(r.Right, r.Top), new PointF(r.Right, r.Top + m) });
            g.DrawLines(p, new[] { new PointF(r.Left, r.Bottom - m), new PointF(r.Left, r.Bottom), new PointF(r.Left + m, r.Bottom) });
            g.DrawLines(p, new[] { new PointF(r.Right - m, r.Bottom), new PointF(r.Right, r.Bottom), new PointF(r.Right, r.Bottom - m) });
        }
    }

    void PenMark(Graphics g, RectangleF r)
    {
        float x = r.X + App.PenX * r.Width, y = r.Y + App.PenY * r.Height, rad = 7;
        var color = App.PenEraser ? Ui.Eraser : App.PenState == 2 ? Ui.Touch : Ui.Hover;
        using (var p = new Pen(color, 2))
        {
            if (App.PenEraser) g.DrawRectangle(p, x - rad, y - rad, rad * 2, rad * 2);
            else g.DrawEllipse(p, x - rad, y - rad, rad * 2, rad * 2);
        }
        if (App.PenState == 2) using (var b = new SolidBrush(color)) g.FillEllipse(b, x - 2.5f, y - 2.5f, 5, 5);
    }

    // ---- devices: one row per cable-connected phone or tablet ----

    void DrawDevices(Graphics g, float y, List<Device> devices, Session active)
    {
        LeftText(g, "Devices", section, Ui.Muted, MainL + 4, y + 8);
        y += 24;
        const float rowH = 62;
        if (devices.Count == 0)
        {
            var empty = new RectangleF(MainL, y, MainR - MainL, rowH);
            Ui.Fill(g, Ui.Surface, empty, 12);
            LeftText(g, "Connect a Galaxy tablet or phone with a USB cable.", body, Ui.Muted, empty.X + 20, empty.Y + rowH / 2 - 9);
            LeftText(g, "USB debugging must be on. Or turn on Wi-Fi connection.", small, Ui.Muted, empty.X + 20, empty.Y + rowH / 2 + 12);
            return;
        }
        var box = new RectangleF(MainL, y, MainR - MainL, rowH * devices.Count);
        Ui.Fill(g, Ui.Surface, box, 12);
        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            float ry = y + i * rowH, cy = ry + rowH / 2;
            if (i > 0) using (var p = new Pen(Ui.Line, 1)) g.DrawLine(p, MainL + 16, ry, MainR - 16, ry);

            // glyph in the device's own proportions
            var glyph = d.Tablet ? new RectangleF(MainL + 18, cy - 11, 32, 22) : new RectangleF(MainL + 27, cy - 14, 14, 28);
            Ui.Stroke(g, Ui.Muted, 1.6f, glyph, 3.5f, false);
            LeftText(g, d.Title, bodyBold, Ui.Text, MainL + 66, cy - 10);

            string state;
            Color color;
            if (d.Note != null) { state = d.Note; color = Ui.Touch; }
            else if (!d.Authorized) { state = "Allow USB debugging on the device"; color = Ui.Eraser; }
            else if (active != null && active.Name == d.Title) { state = "Writing"; color = Ui.Ink; }
            else if (!d.AppInstalled) { state = "InkTether app not installed"; color = Ui.Muted; }
            else { state = "Ready. Open the app on the device"; color = Ui.Ok; }
            using (var b = new SolidBrush(color)) g.FillEllipse(b, MainL + 67, cy + 8, 7, 7);
            LeftText(g, state, small, Ui.Muted, MainL + 84, cy + 12);

            if (d.Authorized)
            {
                string label = d.Busy ? "Installing\u2026" : d.AppInstalled ? "Update app" : "Install app";
                bool primary = (!d.AppInstalled || d.Note != null) && !d.Busy;
                float bw = g.MeasureString(label, small).Width + 30;
                var btn = new RectangleF(MainR - 16 - bw, cy - 16, bw, 32);
                Ui.Fill(g, primary ? Ui.Ink : Ui.Raised, btn, 8);
                Center(g, label, small, d.Busy ? Ui.Muted : Color.White, btn.X + btn.Width / 2, cy);
                var target = d;
                if (!d.Busy) hits.Add(new KeyValuePair<RectangleF, Action>(btn, delegate { App.Install(target); }));
            }
        }
    }

    // ---- settings, in the right column ----

    float Section(Graphics g, string title, float y, float height)
    {
        LeftText(g, title, section, Ui.Muted, SetL + 4, y + 8);
        Ui.Fill(g, Ui.Surface, new RectangleF(SetL, y + 22, SetR - SetL, height), 12);
        return y + 22;
    }

    void Divider(Graphics g, float y)
    {
        using (var p = new Pen(Ui.Line, 1)) g.DrawLine(p, SetL + 16, y, SetR - 16, y);
    }

    void DrawSettings(Graphics g, float y)
    {
        const float rowH = 44;

        // pen
        float top = Section(g, "Pen", y, 92 + rowH);
        LeftText(g, "S Pen button", body, Ui.Text, SetL + 20, top + 20);
        int action = Settings.ButtonAction;
        Segments(g, new RectangleF(SetL + 16, top + 38, SetR - SetL - 32, 32), ButtonNames, action,
            delegate(int i) { Settings.ButtonAction = i; Settings.Save(); App.PushConfig(); });
        LeftText(g, ButtonHints[action], small, Ui.Muted, SetL + 20, top + 80);
        Divider(g, top + 92);
        float cy = top + 92 + rowH / 2;
        LeftText(g, "Pen pressure", body, Ui.Text, SetL + 20, cy);
        Segments(g, new RectangleF(SetR - 16 - 220, cy - 15, 220, 30), new[] { "Soft", "Normal", "Firm" }, Settings.Pressure,
            delegate(int i) { Settings.Pressure = i; Settings.Save(); });

        // screen
        y = top + 92 + rowH + 12;
        top = Section(g, "Screen", y, rowH * 3);
        cy = top + rowH / 2;
        var screens = Screen.AllScreens;
        LeftText(g, "Display", body, Ui.Text, SetL + 20, cy);
        var names = new string[screens.Length];
        for (int i = 0; i < screens.Length; i++) names[i] = "Monitor " + (i + 1) + (screens[i].Primary ? " \u00b7 Primary" : "");
        Segments(g, new RectangleF(SetR - 16 - Math.Min(300, 140 * screens.Length), cy - 15, Math.Min(300, 140 * screens.Length), 30), names,
            Math.Min(Settings.Monitor, screens.Length - 1),
            delegate(int i) { Settings.Monitor = i; if (Settings.AreaMode == 2) Settings.AreaMode = 0; Settings.Save(); App.RefreshTarget(); });

        Divider(g, top + rowH);
        cy += rowH;
        LeftText(g, "Pen area", body, Ui.Text, SetL + 20, cy);
        Segments(g, new RectangleF(SetR - 16 - 300, cy - 15, 300, 30), new[] { "Entire monitor", "Pick window\u2026", "Drag region\u2026" }, Settings.AreaMode,
            delegate(int i)
            {
                if (i == 0) { Settings.AreaMode = 0; Settings.Save(); App.RefreshTarget(); }
                else if (i == 1) BeginInvoke((Action)StartPick);
                else BeginInvoke((Action)PickRegion);
            });

        Divider(g, top + rowH * 2);
        cy += rowH;
        LeftText(g, "Mirror the PC screen to the device", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, Settings.Mirror, delegate { Settings.Mirror = !Settings.Mirror; Settings.Save(); App.PushConfig(); });

        // modes
        y = top + rowH * 3 + 12;
        top = Section(g, "Modes", y, rowH * 3);
        cy = top + rowH / 2;
        LeftText(g, "Presentation mode: pen button = next slide, pen = pointer", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, Settings.Presentation, delegate { Settings.Presentation = !Settings.Presentation; Settings.Save(); App.PushConfig(); });
        Divider(g, top + rowH);
        cy += rowH;
        LeftText(g, "Two-finger scroll and zoom on the device", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, Settings.Gestures, delegate { Settings.Gestures = !Settings.Gestures; Settings.Save(); App.PushConfig(); });
        Divider(g, top + rowH * 2);
        cy += rowH;
        LeftText(g, "Pen position ring on screen", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, Settings.ShowRing, delegate { Settings.ShowRing = !Settings.ShowRing; Settings.Save(); });

        // connection
        y = top + rowH * 3 + 12;
        top = Section(g, "Connection", y, rowH * 2);
        cy = top + rowH / 2;
        LeftText(g, "Wi-Fi connection", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, Settings.Wifi, delegate { Settings.Wifi = !Settings.Wifi; Settings.Save(); });
        if (Settings.Wifi)
        {
            var addrs = App.LocalAddresses(false);
            string info = "Code: " + Settings.Code + (addrs.Count > 0 ? "   \u00b7   " + addrs[0].Key : "");
            float pw = g.MeasureString(info, small).Width + 24;
            var pill = new RectangleF(SetR - 16 - 46 - 14 - pw, cy - 13, pw, 26);
            Ui.Fill(g, Ui.Raised, pill, 13);
            Center(g, info, small, Ui.Eraser, pill.X + pill.Width / 2, cy);
        }
        Divider(g, top + rowH);
        cy += rowH;
        bool autostart = Settings.StartWithWindows;
        LeftText(g, "Start with Windows", body, Ui.Text, SetL + 20, cy);
        Toggle(g, cy, autostart, delegate { Settings.StartWithWindows = !autostart; });
    }

    /// <summary>Segmented control: option 0 sits on the left.</summary>
    void Segments(Graphics g, RectangleF r, string[] options, int selected, Action<int> pick)
    {
        Ui.Fill(g, Ui.Raised, r, 8);
        float w = r.Width / options.Length;
        for (int i = 0; i < options.Length; i++)
        {
            var cell = new RectangleF(r.X + i * w, r.Y, w, r.Height);
            if (i == selected) Ui.Fill(g, Ui.Ink, RectangleF.Inflate(cell, -3, -3), 6);
            Center(g, options[i], small, i == selected ? Color.White : Ui.Muted, cell.X + w / 2, r.Y + r.Height / 2);
            int index = i;
            hits.Add(new KeyValuePair<RectangleF, Action>(cell, delegate { pick(index); }));
        }
    }

    void Toggle(Graphics g, float cy, bool on, Action flip)
    {
        var track = new RectangleF(SetR - 16 - 46, cy - 12, 46, 24);
        Ui.Fill(g, on ? Ui.Ink : Ui.Raised, track, 12);
        if (!on) Ui.Stroke(g, Ui.Line, 1, track, 12, false);
        float knobX = on ? track.Right - 20 : track.X + 4; // "on" sits at the right
        using (var b = new SolidBrush(on ? Color.White : Ui.Muted)) g.FillEllipse(b, knobX, track.Y + 4, 16, 16);
        hits.Add(new KeyValuePair<RectangleF, Action>(RectangleF.Inflate(track, 6, 8), flip));
    }

    // ---- text and input helpers ----

    void LeftText(Graphics g, string s, Font f, Color c, float x, float cy)
    {
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, new RectangleF(x, cy - 14, 640, 28), left);
    }

    void Center(Graphics g, string s, Font f, Color c, float cx, float cy)
    {
        using (var b = new SolidBrush(c)) g.DrawString(s, f, b, new RectangleF(cx - 200, cy - 14, 400, 28), center);
    }

    KeyValuePair<RectangleF, Action>? HitAt(Point p)
    {
        var q = new PointF(p.X / scale, p.Y / scale);
        foreach (var h in hits) if (h.Key.Contains(q)) return h;
        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        Cursor = HitAt(e.Location).HasValue ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        var h = HitAt(e.Location);
        if (!h.HasValue || e.Button != MouseButtons.Left) return;
        h.Value.Value();
        App.Changed();
        Invalidate();
    }
}
