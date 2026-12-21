using DeltaNFD.Services.Plugins;
using DeltaNFD.Views;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    private static string? SidebarDefaultToolTip(string tag) => tag switch
    {
        "shader" => "解决游戏更新后进图卡顿，含缓存清理与预热指引",
        "ace" => "检查与清理异常的反作弊残留组件",
        "runtime" => "检查并修复游戏所需的 VC++ 与 DirectX 运行库",
        "gamemods" => "管理全屏优化、洲洲时刻录制组件与 NVIDIA Reflex 修复",
        "fsr4" => "管理 AMD FSR 4 游戏组件与自动还原",
        "deltagc" => "查看对局日志、GC 卡顿和性能趋势",
        "spoof" => "进阶：特殊兼容场景修改显卡显示型号，随时可还原",
        "clock" => "进阶：调整系统时钟精度，新手保持默认即可",
        "system" => "安全调整 Windows 性能项，修改前自动备份原值",
        _ => null,
    };

    /// <summary>窄窗侧栏收起时展开侧栏并聚焦搜索；侧栏已展开时直达搜索工具并聚焦输入框。</summary>
    internal void OpenToolShelf()
    {
        if (PlayerDeskNavigationLocked || ShelfFlyoutsForShortcut() is not { Length: 0 }) return;
        if (!NavView.IsPaneOpen)
        {
            NavView.IsPaneOpen = true;
            ToolSearchNavigationItem.Focus(FocusState.Programmatic);
            ToolSearchNavigationItem.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            return;
        }
        OpenToolSearch();
    }

    private void OpenShelfEntry(NavigationViewItem item)
    {
        if (!item.SelectsOnInvoked || item.Tag is not string tag) return;
        if (PluginNavigationCatalog.ResolvePluginId(tag) is { } id
            && (!_pluginNavItems.TryGetValue(id, out var live) || !ReferenceEquals(live, item)))
        { SyncPlayerDeskSelection(); return; }
        if (tag == "toolsdesk") OpenToolSearch();
        else NavigateByTag(tag);
    }

    // Null blocks shortcuts; an empty array means that there is no interactive popup.
    private Popup[]? ShelfFlyoutsForShortcut()
    {
        if (!HasWindowPopup()) return [];
        if (ContentFrame.XamlRoot is not { } root) return null;
        // WinUI opens its own Back-button text tip while the button is being invoked. A tooltip
        // made entirely of text, which cannot receive pointer or keyboard input, is not a modal.
        // Filter each popup individually; an accompanying editor, dialog or foreign flyout still wins.
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child is not ToolTip
            { IsHitTestVisible: false, IsTabStop: false, Content: string or TextBlock { IsHitTestVisible: false } }).ToArray();
        return popups.Length == 0 ? [] : null;
    }

    private bool OpenToolSearch()
    {
        var flyouts = ShelfFlyoutsForShortcut();
        if (flyouts is null || !TryNavigatePlayerDesk("toolsdesk") || ContentFrame.Content is not ToolStudioPage search) return false;
        if (NavView.DisplayMode != NavigationViewDisplayMode.Expanded) NavView.IsPaneOpen = false;
        search.FocusToolSearch();
        return true;
    }

    private NavigationViewItem? VisibleShelfItem(NavigationViewItem? active)
    {
        if (active is null) return null;
        return Find(NavView.MenuItems) ?? Find(NavView.FooterMenuItems);

        NavigationViewItem? Find(IEnumerable<object> items)
        {
            foreach (var node in items.OfType<NavigationViewItem>())
            {
                if (ReferenceEquals(node, active)) return node;
                if (Find(node.MenuItems) is { } match) return match;
            }
            return null;
        }
    }

    private void SelectShelfHighlight(NavigationViewItem? highlight)
    {
        if (ReferenceEquals(NavView.SelectedItem, highlight)) return;
        NavView.SelectedItem = highlight;
    }

    private void InitializeToolNavigation()
    {
        foreach (var branch in EnumerateNavItems().Where(item => !item.SelectsOnInvoked && item.MenuItems.Count > 0))
            DeskNavigationChevronInk.Attach(branch);
    }
}
