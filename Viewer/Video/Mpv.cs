using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Viewer.Video;

/// <summary>mpv から届くイベント（イベントスレッドで発生する）。</summary>
public abstract record MpvEvent
{
    /// <summary>監視中のプロパティが変化した。Value は double / bool / string / null。</summary>
    public sealed record Property(string Name, object? Value) : MpvEvent;
    public sealed record StartFile : MpvEvent;
    public sealed record FileLoaded : MpvEvent;
    /// <summary>読み込み直後またはシーク後の最初のフレームが出た。</summary>
    public sealed record PlaybackRestart : MpvEvent;
    /// <summary>Reason は mpv_end_file_reason（0=EOF, 2=STOP, 4=ERROR）。</summary>
    public sealed record EndFile(int Reason, string ErrorText) : MpvEvent;
    public sealed record Log(string Prefix, string Level, string Text) : MpvEvent;
    public sealed record Shutdown : MpvEvent;
}

public sealed class MpvException : Exception
{
    public MpvException(string message) : base(message) { }
}

/// <summary>
/// libmpv（client API）の最小バインディング。mpv は自前のスレッドでデコードし、
/// "wid" オプションで渡した子ウィンドウへ描画する。こちらはコマンド送信とイベント受信だけを行う。
///
/// libmpv-2.dll は exe の隣に置く（単一 exe には含めない。LGPL のため利用者が差し替えられる形にする）。
/// 開発時は環境変数 VIEWER_MPV_DLL、または出力フォルダーへコピーされた DLL を使う。
/// </summary>
public sealed class Mpv : IDisposable
{
    private const string Lib = "libmpv-2";
    public const string DllName = "libmpv-2.dll";

    private const int FormatString = 1, FormatFlag = 3, FormatDouble = 5;
    private const int EvNone = 0, EvShutdown = 1, EvLog = 2, EvStartFile = 6, EvEndFile = 7,
        EvFileLoaded = 8, EvPlaybackRestart = 21, EvPropertyChange = 22;

    [DllImport(Lib)] private static extern IntPtr mpv_create();
    [DllImport(Lib)] private static extern int mpv_initialize(IntPtr ctx);
    [DllImport(Lib)] private static extern void mpv_terminate_destroy(IntPtr ctx);
    [DllImport(Lib)] private static extern int mpv_set_option_string(IntPtr ctx, byte[] name, byte[] data);
    [DllImport(Lib)] private static extern int mpv_set_property_string(IntPtr ctx, byte[] name, byte[] data);
    [DllImport(Lib)] private static extern IntPtr mpv_get_property_string(IntPtr ctx, byte[] name);
    [DllImport(Lib)] private static extern int mpv_command(IntPtr ctx, IntPtr[] args);
    [DllImport(Lib)] private static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, IntPtr[] args);
    [DllImport(Lib)] private static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, byte[] name, int format);
    [DllImport(Lib)] private static extern int mpv_request_log_messages(IntPtr ctx, byte[] minLevel);
    [DllImport(Lib)] private static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);
    [DllImport(Lib)] private static extern void mpv_wakeup(IntPtr ctx);
    [DllImport(Lib)] private static extern IntPtr mpv_error_string(int error);
    [DllImport(Lib)] private static extern void mpv_free(IntPtr data);

    private static readonly object LoadLock = new();
    private static IntPtr _module;
    private static bool _resolverSet;

    /// <summary>libmpv-2.dll の場所。見つからなければ null。</summary>
    public static string? FindDll()
    {
        var env = Environment.GetEnvironmentVariable("VIEWER_MPV_DLL");
        if (!string.IsNullOrEmpty(env) && File.Exists(env)) return env;
        foreach (var dir in new[] { Backend.AppPaths.ExeDir, AppContext.BaseDirectory })
        {
            var p = Path.Combine(dir, DllName);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static void EnsureLoaded()
    {
        lock (LoadLock)
        {
            if (_module != IntPtr.Zero) return;
            var path = FindDll() ?? throw new MpvException($"{DllName} が見つかりません（Viewer.exe と同じフォルダーに置いてください）");
            try { _module = NativeLibrary.Load(path); }
            catch (Exception e) { throw new MpvException($"{DllName} を読み込めません: {e.Message}"); }
            if (!_resolverSet)
            {
                _resolverSet = true;
                NativeLibrary.SetDllImportResolver(Assembly.GetExecutingAssembly(),
                    (name, _, _) => name == Lib ? _module : IntPtr.Zero);
            }
        }
    }

    private static byte[] U8(string s) => Encoding.UTF8.GetBytes(s + "\0");
    private static string Str(IntPtr p) => p == IntPtr.Zero ? "" : Marshal.PtrToStringUTF8(p) ?? "";

    private IntPtr _ctx;
    private readonly Thread _thread;
    private volatile bool _stop;

    /// <summary>イベント通知。mpv のイベントスレッドから呼ばれる（UI スレッドではない）。</summary>
    public event Action<MpvEvent>? Event;

    /// <summary>DLL が無い・オプションを mpv が拒否した場合は <see cref="MpvException"/>。</summary>
    public Mpv(IEnumerable<KeyValuePair<string, string>> options, string logLevel = "warn")
    {
        EnsureLoaded();
        _ctx = mpv_create();
        if (_ctx == IntPtr.Zero) throw new MpvException("mpv_create に失敗しました");
        try
        {
            foreach (var (k, v) in options)
                Check(mpv_set_option_string(_ctx, U8(k), U8(v)), $"option {k}={v}");
            Check(mpv_initialize(_ctx), "mpv_initialize");
            Check(mpv_request_log_messages(_ctx, U8(logLevel)), "mpv_request_log_messages");
        }
        catch
        {
            mpv_terminate_destroy(_ctx);
            _ctx = IntPtr.Zero;
            throw;
        }
        _thread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
        _thread.Start();
    }

    private static void Check(int rc, string what)
    {
        if (rc < 0) throw new MpvException($"{what}: {Str(mpv_error_string(rc))}");
    }

    private static IntPtr[] Argv(string[] args, out IntPtr[] toFree)
    {
        var argv = new IntPtr[args.Length + 1];
        for (var i = 0; i < args.Length; i++) argv[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
        toFree = argv;
        return argv;
    }

    private static void Free(IntPtr[] argv)
    {
        foreach (var p in argv) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
    }

    /// <summary>コマンドを非同期で送る（UI スレッドを止めない）。失敗は mpv のログに出る。</summary>
    public void Command(params string[] args)
    {
        if (_ctx == IntPtr.Zero) return;
        var argv = Argv(args, out var toFree);
        try { mpv_command_async(_ctx, 0, argv); }
        finally { Free(toFree); }
    }

    /// <summary>コマンドを同期で実行する。失敗は <see cref="MpvException"/>。</summary>
    public void CommandSync(params string[] args)
    {
        if (_ctx == IntPtr.Zero) return;
        var argv = Argv(args, out var toFree);
        try { Check(mpv_command(_ctx, argv), "command " + string.Join(" ", args)); }
        finally { Free(toFree); }
    }

    /// <summary>プロパティを設定する。成功したら true（失敗しても例外は投げない）。</summary>
    public bool Set(string name, string value)
        => _ctx != IntPtr.Zero && mpv_set_property_string(_ctx, U8(name), U8(value)) >= 0;

    /// <summary>プロパティを mpv の文字列表現で読む（リストやマップは JSON）。取れなければ null。</summary>
    public string? Get(string name)
    {
        if (_ctx == IntPtr.Zero) return null;
        var p = mpv_get_property_string(_ctx, U8(name));
        if (p == IntPtr.Zero) return null;
        try { return Str(p); }
        finally { mpv_free(p); }
    }

    public void ObserveDouble(string name) => Observe(name, FormatDouble);
    public void ObserveFlag(string name) => Observe(name, FormatFlag);
    public void ObserveString(string name) => Observe(name, FormatString);

    private void Observe(string name, int format)
    {
        if (_ctx != IntPtr.Zero) Check(mpv_observe_property(_ctx, 0, U8(name), format), $"observe {name}");
    }

    private void EventLoop()
    {
        while (!_stop)
        {
            var ev = mpv_wait_event(_ctx, 1.0);
            if (ev == IntPtr.Zero) continue;
            // mpv_event { int event_id; int error; uint64 reply_userdata; void *data; }
            var id = Marshal.ReadInt32(ev, 0);
            if (id == EvNone) continue;
            var data = Marshal.ReadIntPtr(ev, 16);
            MpvEvent? e = null;
            switch (id)
            {
                case EvPropertyChange:
                {
                    // mpv_event_property { const char *name; mpv_format format; void *data; }
                    var name = Str(Marshal.ReadIntPtr(data, 0));
                    var format = Marshal.ReadInt32(data, 8);
                    var value = Marshal.ReadIntPtr(data, 16);
                    object? v = null;
                    if (value != IntPtr.Zero)
                    {
                        if (format == FormatDouble) v = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(value));
                        else if (format == FormatFlag) v = Marshal.ReadInt32(value) != 0;
                        else if (format == FormatString) v = Str(Marshal.ReadIntPtr(value));
                    }
                    e = new MpvEvent.Property(name, v);
                    break;
                }
                case EvLog:
                    // mpv_event_log_message { const char *prefix, *level, *text; ... }
                    e = new MpvEvent.Log(Str(Marshal.ReadIntPtr(data, 0)), Str(Marshal.ReadIntPtr(data, 8)),
                        Str(Marshal.ReadIntPtr(data, 16)).TrimEnd());
                    break;
                case EvEndFile:
                {
                    // mpv_event_end_file { mpv_end_file_reason reason; int error; ... }
                    var reason = Marshal.ReadInt32(data, 0);
                    var error = Marshal.ReadInt32(data, 4);
                    e = new MpvEvent.EndFile(reason, error < 0 ? Str(mpv_error_string(error)) : "");
                    break;
                }
                case EvStartFile: e = new MpvEvent.StartFile(); break;
                case EvFileLoaded: e = new MpvEvent.FileLoaded(); break;
                case EvPlaybackRestart: e = new MpvEvent.PlaybackRestart(); break;
                case EvShutdown: e = new MpvEvent.Shutdown(); break;
            }
            if (e != null)
            {
                try { Event?.Invoke(e); } catch { /* 受け手の例外でイベントスレッドを落とさない */ }
            }
            if (id == EvShutdown) break;
        }
    }

    /// <summary>再生を止めてすべて解放する。mpv のスレッドが終わるまで待つ。二重呼び出し可。</summary>
    public void Dispose()
    {
        var ctx = _ctx;
        if (ctx == IntPtr.Zero) return;
        _stop = true;
        mpv_wakeup(ctx);
        if (Thread.CurrentThread != _thread) _thread.Join(3000);
        _ctx = IntPtr.Zero;
        mpv_terminate_destroy(ctx);
    }
}
