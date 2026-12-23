using System.Windows;

namespace Viewer;

/// <summary>
/// 動画ウィンドウ（仕様 §4 の画像ウィンドウを踏襲した簡易版・単一インスタンス）。
/// 映像は mpv が子ウィンドウ（VideoHost）へ描き、その上に背景を透過にした WebView2
/// （video.html の操作画面）を重ねる。操作画面の全画面ボタンに追随するため、ImageWindow と
/// 同じフルスクリーン切替を持つ。
/// </summary>
public partial class VideoWindow : Window
{
    private WindowStyle _prevStyle;
    private WindowState _prevState;
    private ResizeMode _prevResize;
    private bool _isFullscreen;

    /// <summary>全画面表示中か。全画面中に閉じたときはサイズ設定を保存しないために使う。</summary>
    public bool IsFullscreen => _isFullscreen;

    public VideoWindow()
    {
        InitializeComponent();
        // アクティブになるたび WebView2 へキーボードフォーカスを移す（ImageWindow と同じ対策）。
        Activated += (_, _) => View.Focus();
    }

    /// <summary>シークバーのプレビュー用の子ウィンドウを配置する（DIP）。null で隠す。</summary>
    public void LayoutPreview((double X, double Y, double W, double H)? rect)
    {
        if (rect is not { } r)
        {
            PreviewHost.Visibility = Visibility.Hidden;
            return;
        }
        PreviewHost.Margin = new Thickness(Math.Round(r.X), Math.Round(r.Y), 0, 0);
        PreviewHost.Width = Math.Max(1, Math.Round(r.W));
        PreviewHost.Height = Math.Max(1, Math.Round(r.H));
        PreviewHost.Visibility = Visibility.Visible;
    }

    /// <summary>子ウィンドウの重なり順を、下から 映像・プレビュー・操作画面 にする。</summary>
    public void OrderVideoWindows()
    {
        PreviewHost.SendToBottom();
        VideoHost.SendToBottom();
    }

    /// <summary>フルスクリーン切替（HTML 全画面要素への追随用）。</summary>
    public void SetFullscreen(bool on)
    {
        if (on == _isFullscreen) return;

        if (on)
        {
            _prevStyle = WindowStyle;
            _prevState = WindowState;
            _prevResize = ResizeMode;

            // 一旦 Normal にしないと Maximized+None が効かないことがある。
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowStyle = _prevStyle;
            ResizeMode = _prevResize;
            WindowState = _prevState;
            _isFullscreen = false;
        }
    }
}
