using System.ComponentModel;
using System.Windows.Media;

namespace Viewer.Shell;

/// <summary>
/// フォルダーツリーの 1 行（TreeView にデータバインドする表示モデル）。
/// 子が数万件あるフォルダーを展開しても固まらないよう、ツリーは UI 仮想化している。画面に見えて
/// いる行だけが TreeViewItem になり、それ以外はこの軽いオブジェクトのまま保持される。
/// そのため展開・選択の状態は TreeViewItem ではなくここに持つ（行は画面外に出ると破棄される）。
/// 生成後は UI スレッドからのみ触ること（生成だけは列挙スレッドで行う）。
/// </summary>
public sealed class ShellTreeItem : INotifyPropertyChanged
{
    private static readonly IReadOnlyList<ShellTreeItem> NoChildren = Array.Empty<ShellTreeItem>();
    // 未読込のフォルダーに展開矢印を出すための仮の子。展開して読み込みが終わるまでの間だけ見える。
    private static readonly IReadOnlyList<ShellTreeItem> LoadingChildren = new[] { new ShellTreeItem() };

    private IReadOnlyList<ShellTreeItem> _children = NoChildren;
    private Task<IReadOnlyList<ShellTreeItem>>? _loading;
    private ImageSource? _icon;
    private bool _iconPending; // 未取得（最初に表示されたときに取りに行く）
    private bool _hasIconSlot;
    private bool _isExpanded;
    private bool _isSelected;

    /// <summary>対応するシェルノード。「読み込み中…」の仮の行では null。</summary>
    public ShellNode? Node { get; }
    public ShellTreeItem? Parent { get; }

    public ShellTreeItem(ShellNode node, ShellTreeItem? parent)
    {
        Node = node;
        Parent = parent;
        _icon = node.Icon;
        _iconPending = node.Icon == null && node.IconDeferred;
        _hasIconSlot = node.Icon != null || _iconPending;
        if (node.HasChildren) _children = LoadingChildren; // 実際の子は展開時に遅延列挙する
    }

    private ShellTreeItem() { } // 「読み込み中…」

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsPlaceholder => Node == null;
    public string DisplayName => Node?.DisplayName ?? "読み込み中…";

    public IReadOnlyList<ShellTreeItem> Children
    {
        get => _children;
        private set { _children = value; Raise(nameof(Children)); }
    }

    /// <summary>シェルアイコン。列挙時に取得しなかった行は、最初に表示されたとき（＝バインドが
    /// 初めて値を読んだとき）にバックグラウンドで取得し、取れたら差し替える。</summary>
    public ImageSource? Icon
    {
        get
        {
            if (_iconPending)
            {
                _iconPending = false;
                _ = LoadIconAsync();
            }
            return _icon;
        }
    }

    /// <summary>アイコンの表示枠を確保するか。取得待ちの間も枠を空けておき、アイコンが入った
    /// ときに名前が横にずれないようにする。アイコンの無いノードは枠ごと詰める。</summary>
    public bool HasIconSlot => _hasIconSlot;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            Raise(nameof(IsExpanded));
            if (value) _ = EnsureChildrenLoadedAsync();
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            Raise(nameof(IsSelected));
        }
    }

    /// <summary>子を（未読込なら）バックグラウンドで列挙して返す。同時に何度呼ばれても列挙は 1 回。
    /// 列挙できなかった場合は空（展開矢印が消える）。</summary>
    public Task<IReadOnlyList<ShellTreeItem>> EnsureChildrenLoadedAsync() => _loading ??= LoadChildrenAsync();

    private async Task<IReadOnlyList<ShellTreeItem>> LoadChildrenAsync()
    {
        IReadOnlyList<ShellTreeItem> items = NoChildren;
        if (Node is { HasChildren: true } node)
        {
            try
            {
                items = await Task.Run(async () =>
                {
                    var nodes = await node.GetChildrenAsync().ConfigureAwait(false);
                    var list = new ShellTreeItem[nodes.Count];
                    for (var i = 0; i < list.Length; i++) list[i] = new ShellTreeItem(nodes[i], this);
                    return (IReadOnlyList<ShellTreeItem>)list;
                });
            }
            catch
            {
                items = NoChildren;
            }
        }
        Children = items;
        return items;
    }

    private async Task LoadIconAsync()
    {
        try
        {
            _icon = await Node!.LoadIconAsync();
        }
        catch
        {
            // アイコン無しで表示する
        }
        if (_icon != null)
        {
            Raise(nameof(Icon));
        }
        else
        {
            _hasIconSlot = false;
            Raise(nameof(HasIconSlot));
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
