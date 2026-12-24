using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Viewer.Video;

/// <summary>
/// 再生エンジン（<see cref="Native.NativePlayer"/>）が映像を描く子ウィンドウ。
/// 動画ウィンドウでは、この上に背景を透過にした WebView2（操作画面）を重ねる。
/// 入力はすべて WebView2 側で受けるので、この窓は無効化（WS_DISABLED）しておく。
/// </summary>
public sealed class VideoSurfaceHost : HwndHost
{
    private const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_DISABLED = 0x08000000,
        WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
    private const int WM_SIZE = 0x0005, WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014, BLACK_BRUSH = 4;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string? windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr Hdc;
        public int Erase;
        public RECT Paint;
        public int Restore, IncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Reserved;
    }
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    /// <summary>子ウィンドウの HWND（未作成なら 0）。</summary>
    public IntPtr VideoHandle { get; private set; }

    /// <summary>子ウィンドウの大きさが変わった（再生エンジンが描画先を作り直す）。</summary>
    public event Action? Resized;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        // 再生エンジンはこの窓へ直接描く。この窓自体は WndProc で黒く塗る
        // （描き始める前や、再生エンジンを起動できなかったときに黒い面を見せる）。
        VideoHandle = CreateWindowExW(0, "STATIC", null,
            WS_CHILD | WS_VISIBLE | WS_DISABLED | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            0, 0, 16, 16, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (VideoHandle == IntPtr.Zero) throw new InvalidOperationException("動画用の子ウィンドウを作成できません");
        return new HandleRef(this, VideoHandle);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_SIZE) Resized?.Invoke();
        if (msg == WM_ERASEBKGND)
        {
            GetClientRect(hwnd, out var rc);
            FillRect(wParam, ref rc, GetStockObject(BLACK_BRUSH));
            handled = true;
            return new IntPtr(1);
        }
        if (msg == WM_PAINT)
        {
            var hdc = BeginPaint(hwnd, out var ps);
            GetClientRect(hwnd, out var rc);
            FillRect(hdc, ref rc, GetStockObject(BLACK_BRUSH));
            EndPaint(hwnd, ref ps);
            handled = true;
            return IntPtr.Zero;
        }
        return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    /// <summary>兄弟ウィンドウ（WebView2）の下へ送る。</summary>
    public void SendToBottom()
    {
        if (VideoHandle != IntPtr.Zero)
            SetWindowPos(VideoHandle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        DestroyWindow(hwnd.Handle);
        VideoHandle = IntPtr.Zero;
    }
}
