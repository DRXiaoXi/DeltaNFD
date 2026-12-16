using DeltaNFD.Services;
using DeltaNFD.Services.Plugins;
using DeltaNFD.Views;
using Microsoft.UI.Xaml.Navigation;

namespace DeltaNFD;

public sealed partial class MainWindow
{
    // Exactly the entries already accepted by the sidebar's PluginNavigationCatalog.Build; no
    // discovery, authorization, launch or reconnect is performed by either studio view.
    internal IReadOnlyList<PlayerDeskEntry> StudioPluginEntries { get; private set; } = [];

    private void PublishStudioPlugins(IReadOnlyList<PluginNavigationEntry> reviewed)
    {
        var next = reviewed.Select(item => new PlayerDeskEntry(PluginNavigationCatalog.TagFor(item.PluginId),
            item.Label, $"{item.Author} · {item.PluginId} · v{item.Version} · {item.StatusText}", item.Name,
            new PlayerDeskPackage(item.PluginId, item.Version, item.PackageSha256, item.State.ToString())) { PluginIcon = item.Icon }).ToArray();
        if (StudioPluginEntries.SequenceEqual(next)) return;
        var current = next.ToDictionary(entry => entry.Tag, StringComparer.Ordinal);
        var obsolete = StudioPluginEntries.Where(old => !current.TryGetValue(old.Tag, out var now) || old.Package != now.Package)
            .Select(old => old.Package!.Id).ToHashSet(StringComparer.Ordinal);
        StudioPluginEntries = next;
        // An inactive plugin page may also be in history. A replaced package with the same ID
        // must be chosen afresh, never reopened using the old back/forward entry.
        void Prune(IList<PageStackEntry> stack)
        {
            for (var i = stack.Count - 1; i >= 0; i--)
                if (stack[i].SourcePageType == typeof(PluginEntryPage) && stack[i].Parameter is string id && obsolete.Contains(id))
                    stack.RemoveAt(i);
        }
        if (obsolete.Count != 0) { Prune(ContentFrame.BackStack); Prune(ContentFrame.ForwardStack); }
    }

    internal bool IsStudioPackageCurrent(PlayerDeskEntry expected)
    {
        // A change notification can be queued behind the click. Compare the actual committed
        // index, including the displayed authorization state, not the label or just the route ID.
        if (expected.Package is { } stamp && expected.Tag == PluginNavigationCatalog.TagFor(stamp.Id)
            && _pluginNavItems.ContainsKey(stamp.Id) && StudioPluginEntries.Contains(expected)
            && ServiceLocator.Plugins.Index.TryGet(stamp.Id, out var live, out _) && live is not null
            && stamp.Matches(live.Id, live.Version, live.PackageSha256, live.State.ToString())) return true;
        OnPluginsChanged();
        return false;
    }
}
