using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.InteropServices;
using Viewer.Video.Native;

namespace NativeTest;

// Test window for the player engine (Viewer/Video/Native).
//   NativeTest.exe <file> [--log <path>] [--script "<cmd>;<cmd>;..."] [--bob]
// Keys: Space pause, Left/Right seek 5s (Shift: keyframe), ,/. frame step, Up/Down speed,
//       M mute, D deinterlace, L loop, S screenshot, Home/End.
// Script commands: wait <sec> | pause | play | seek <sec> | kseek <sec> | speed <x> | step | back |
//       shot <file> | deint blend|bob | adaptive on|off | sharp on|off | driver on|off | hwdec on|off | loop on|off | ab <a> <b> | load <file> | stop | quit
internal static class Program
{
    private static StreamWriter? _log;
    private static readonly object LogLock = new();
    private static readonly System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew();

    private static void Log(string s)
    {
        lock (LogLock)
        {
            _log?.WriteLine($"{Sw.Elapsed.TotalSeconds,8:0.000} {s}");
            _log?.Flush();
        }
    }

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 0) { MessageBox.Show("NativeTest.exe <file> [--log path] [--script \"...\"] [--bob]"); return; }
        string? script = null;
        var bob = false;
        var size = new Size(960, 540);
        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--log") _log = new StreamWriter(args[++i], false);
            else if (args[i] == "--script") script = args[++i];
            else if (args[i] == "--bob") bob = true;
            else if (args[i] == "--size") { var wh = args[++i].Split('x'); size = new Size(int.Parse(wh[0]), int.Parse(wh[1])); }
        }
        ApplicationConfiguration.Initialize();
        var form = new Form { Text = "NativeTest", ClientSize = size, BackColor = Color.Black, KeyPreview = true };
        form.Show();

        double time = 0, duration = 0, speed = 1;
        bool paused = false, eof = false, seeking = false, loop = false, muted = false;
        var frames = 0;
        var player = new NativePlayer(form.Handle) { Log = s => Log("LOG " + s) };
        player.State += (name, value) =>
        {
            switch (name)
            {
                case "time": time = (double)value!; frames++; return; // too chatty to log each one
                case "duration": duration = (double)value!; break;
                case "pause": paused = (bool)value!; break;
                case "eof": eof = (bool)value!; break;
                case "seeking": seeking = (bool)value!; break;
                case "speed": speed = (double)value!; break;
            }
            Log($"STATE {name}={Convert.ToString(value, CultureInfo.InvariantCulture)} (t={time:0.000})");
        };
        player.Event += (type, msg) => Log($"EVENT {type} {msg} (t={time:0.000})");
        if (bob) player.SetDeinterlace(DeinterlaceMode.Bob60);
        player.Load(args[0], false);

        var title = new System.Windows.Forms.Timer { Interval = 250 };
        title.Tick += (_, _) =>
        {
            form.Text = $"NativeTest {time:0.00}/{duration:0.00} x{speed:0.##}{(paused ? " paused" : "")}{(eof ? " eof" : "")}{(seeking ? " seeking" : "")}";
            Log($"TICK t={time:0.000} dur={duration:0.000} paused={paused} eof={eof} seeking={seeking}");
        };
        title.Start();
        form.Resize += (_, _) => player.NotifyResize();

        async void Shot(string file)
        {
            try
            {
                var (bgra, w, h, t) = await player.CaptureAsync();
                using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                var bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                for (var y = 0; y < h; y++) Marshal.Copy(bgra, y * w * 4, bd.Scan0 + y * bd.Stride, w * 4);
                bmp.UnlockBits(bd);
                bmp.Save(file, ImageFormat.Png);
                Log($"SHOT {file} {w}x{h} t={t:0.000}");
            }
            catch (Exception e) { Log("SHOT failed: " + e.Message); }
        }

        var deintBob = bob;
        form.KeyDown += (_, e) =>
        {
            switch (e.KeyCode)
            {
                case Keys.Space: player.SetPaused(!paused); break;
                case Keys.Left: player.Seek(Math.Max(0, time - 5), !e.Shift); break;
                case Keys.Right: player.Seek(time + 5, !e.Shift); break;
                case Keys.Home: player.Seek(0); break;
                case Keys.End: player.Seek(Math.Max(0, duration - 3)); break;
                case Keys.Oemcomma: player.FrameStep(true); break;
                case Keys.OemPeriod: player.FrameStep(false); break;
                case Keys.Up: player.SetSpeed(speed * 1.25); break;
                case Keys.Down: player.SetSpeed(speed / 1.25); break;
                case Keys.M: muted = !muted; player.SetMuted(muted); break;
                case Keys.L: loop = !loop; player.SetLoop(loop); break;
                case Keys.D: deintBob = !deintBob; player.SetDeinterlace(deintBob ? DeinterlaceMode.Bob60 : DeinterlaceMode.Blend30); break;
                case Keys.S: Shot(Path.Combine(AppContext.BaseDirectory, "shot.png")); break;
            }
        };

        if (script != null)
        {
            var inv = CultureInfo.InvariantCulture;
            _ = Task.Run(async () =>
            {
                foreach (var raw in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var p = raw.Split(' ', 2, StringSplitOptions.TrimEntries);
                    var arg = p.Length > 1 ? p[1] : "";
                    Log("CMD " + raw);
                    switch (p[0])
                    {
                        case "wait": await Task.Delay((int)(double.Parse(arg, inv) * 1000)); break;
                        case "pause": player.SetPaused(true); break;
                        case "play": player.SetPaused(false); break;
                        case "seek": player.Seek(double.Parse(arg, inv)); break;
                        case "kseek": player.Seek(double.Parse(arg, inv), false); break;
                        case "speed": player.SetSpeed(double.Parse(arg, inv)); break;
                        case "step": player.FrameStep(false); break;
                        case "back": player.FrameStep(true); break;
                        case "shot": form.BeginInvoke(() => Shot(arg)); break;
                        case "deint": player.SetDeinterlace(arg == "bob" ? DeinterlaceMode.Bob60 : arg == "off" ? DeinterlaceMode.None : DeinterlaceMode.Blend30); break;
                        case "driver": player.SetDriverProcessing(arg == "on"); break;
                        case "hwdec": player.SetHardwareDecode(arg == "on"); break;
                        case "adaptive": player.SetAdaptiveDeinterlace(arg == "on"); break;
                        case "sharp": player.SetSharpScaling(arg == "on"); break;
                        case "loop": player.SetLoop(arg == "on"); break;
                        case "mute": player.SetMuted(arg == "on"); break;
                        case "ab": { var ab = arg.Split(' '); player.SetAbLoop(double.Parse(ab[0], inv), double.Parse(ab[1], inv)); break; }
                        case "load": player.Load(arg, false); break;
                        case "stop": player.Stop(); break;
                        case "quit": form.BeginInvoke(form.Close); return;
                    }
                }
            });
        }

        Application.Run(form);
        player.Dispose();
        Log("EXIT frames=" + frames);
        _log?.Dispose();
    }
}
