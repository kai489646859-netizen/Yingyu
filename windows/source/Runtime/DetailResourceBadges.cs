using System.Runtime.CompilerServices;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Yingyu.Update;

public static class DetailResourceBadges
{
    static readonly ConditionalWeakTable<object, State> States = new();

    // Playback selection is authoritative. A separate detail-only metadata read
    // covers episodes, local ISO/STRM and suppressed playback prefetch.
    public static MediaSourceInfo? Capture(MediaSourceInfo? selected, object page, EmbyItem item, EmbyApiClient client, List<MediaSourceInfo> sources)
    {
        var element = (FrameworkElement)page;
        element.DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(client, Access.Get<EmbyApiClient?>(page, "_client")) || Access.Get<EmbyItem?>(page, "_detailPlayableItem")?.Id != item.Id) return;
            var state = States.GetValue(page, p => new State((FrameworkElement)p));
            state.Item = item.Id; state.Client = client; state.Sources = sources.ToArray(); state.Selected = selected; state.Refresh();
        });
        return selected;
    }

    public static void Refresh(object page)
    {
        if (Access.Get<TextBlock?>(page, "DetailMetadataText") is null) return;
        States.GetValue(page, p => new State((FrameworkElement)p)).Refresh();
    }

    public static async Task<PlaybackInfoResponse> VersionInfo(EmbyApiClient client, string itemId, long? maximumStreamingBitrate,
        long? startTimeTicks, TimeSpan? timeout, CancellationToken token, Action<string, TimeSpan>? timing, object page)
    {
        bool Current() => ReferenceEquals(client, Access.Get<EmbyApiClient?>(page, "_client"))
            && Access.Get<EmbyItem?>(page, "_detailPlayableItem")?.Id == itemId
            && Access.Get<Grid?>(page, "DetailView")?.Visibility == Visibility.Visible;
        token.ThrowIfCancellationRequested();
        if (!Current()) throw new OperationCanceledException();
        States.TryGetValue(page, out var state);
        string? savedSourceId = ReadSavedSourceId(page, itemId);

        List<MediaSourceInfo> DialogChoices(IEnumerable<MediaSourceInfo> choices)
        {
            var sorted = ResourceSourceInfo.SortVersions(choices, id => state?.MetadataFor(itemId, client, id));
            return sorted.Select((source, index) => ResourceSourceInfo.DialogSource(
                source,
                state?.MetadataFor(itemId, client, source.Id),
                index + 1,
                selected: savedSourceId != null && string.Equals(source.Id, savedSourceId, StringComparison.Ordinal))).ToList();
        }

        if (state?.VersionChoices(itemId, client) is { Length: > 1 } choices)
            return new PlaybackInfoResponse { MediaSources = DialogChoices(choices) };

        var response = await client.GetDirectPlaybackInfoAsync(itemId, timeout, token, timing);
        if (!Current()) throw new OperationCanceledException();
        return new PlaybackInfoResponse
        {
            PlaySessionId = response.PlaySessionId,
            MediaSources = DialogChoices(DistinctVersions(response.MediaSources, []))
        };
    }

    static string? ReadSavedSourceId(object page, string itemId)
    {
        try
        {
            var state = Access.Get<DesktopLibraryState>(page, "_desktopState");
            var scope = page.GetType().GetProperty("DesktopScope",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.GetValue(page)?.ToString();
            if (scope != null && state.Versions.TryGetValue(scope + "|" + itemId, out var id)) return id;
        }
        catch { }
        return null;
    }

    internal static MediaSourceInfo[] DistinctVersions(IEnumerable<MediaSourceInfo> playback, IEnumerable<MediaSourceInfo> metadata)
        => playback.Concat(metadata).Where(source => source != null && !string.IsNullOrWhiteSpace(source.Id))
            .DistinctBy(source => source.Id, StringComparer.Ordinal).ToArray();

    public static Task<ContentDialogResult> ShowVersions(ContentDialog dialog)
    {
        if (dialog.Content is ListView list)
        {
            list.FontSize = 13.5;
            list.MaxHeight = 480;
            list.MinWidth = 440;
            var style = new Style(typeof(ListViewItem));
            style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 38d));
            style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 6, 10, 6)));
            list.ItemContainerStyle = style;
        }
        return ModalProtection.Show(dialog);
    }

    sealed class State
    {
        readonly FrameworkElement page;
        readonly StackPanel root = new() { Name = "DetailResourceBadges", Spacing = 8, Margin = new(0, 8, 0, 6) };
        readonly StackPanel badgeBlock = new() { Spacing = 6, IsHitTestVisible = false };
        readonly TextBlock caption = new() { Text = "资源信息", FontSize = 12, Opacity = .72 };
        readonly StackPanel rows = new() { Spacing = 6 };
        readonly StackPanel siblingSection = new() { Spacing = 6, Visibility = Visibility.Collapsed };
        readonly TextBlock siblingCaption = new() { FontSize = 12, Opacity = .72 };
        readonly ScrollViewer siblingScroll = new()
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Disabled,
        };
        readonly StackPanel siblingRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
        readonly List<Border> badges = new();
        internal string? Item; internal EmbyApiClient? Client;
        internal MediaSourceInfo[] Sources = []; internal MediaSourceInfo? Selected;
        EmbyApiClient? metadataClient; string? metadataItem; EmbySession? metadataSession;
        CancellationTokenSource? pending;
        MediaSourceInfo[] metadata = [];
        bool metadataFailed;
        string? renderedSiblingsItemId;

        internal State(FrameworkElement page)
        {
            this.page = page;
            badgeBlock.Children.Add(caption);
            badgeBlock.Children.Add(rows);
            siblingScroll.Content = siblingRow;
            siblingSection.Children.Add(siblingCaption);
            siblingSection.Children.Add(siblingScroll);
            root.Children.Add(badgeBlock);
            root.Children.Add(siblingSection);
            root.SizeChanged += (_, _) => Arrange();
            page.Unloaded += (_, _) =>
            {
                pending?.Cancel(); pending = null;
                metadata = []; metadataItem = null; metadataClient = null; metadataSession = null;
                Sources = []; Selected = null; Item = null; Client = null;
                renderedSiblingsItemId = null;
                root.Visibility = Visibility.Collapsed;
            };
            if (Access.Get<Grid?>(page, "DetailView") is { } detail)
                detail.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => Refresh());
        }

        internal MediaSourceInfo[] VersionChoices(string item, EmbyApiClient client)
            => DistinctVersions(
                Item == item && ReferenceEquals(Client, client) ? Sources : [],
                metadataItem == item && ReferenceEquals(metadataClient, client)
                    && ReferenceEquals(metadataSession, Access.Get<EmbySession?>(page, "_session")) ? metadata : []);

        internal MediaSourceInfo? MetadataFor(string item, EmbyApiClient client, string source)
            => metadataItem == item && ReferenceEquals(metadataClient, client)
                && ReferenceEquals(metadataSession, Access.Get<EmbySession?>(page, "_session"))
                ? metadata.FirstOrDefault(entry => entry.Id == source) : null;

        internal void Refresh()
        {
            var item = Access.Get<EmbyItem?>(page, "_detailPlayableItem");
            var detailItem = Access.Get<EmbyItem?>(page, "_currentDetailItem") ?? item;
            var client = Access.Get<EmbyApiClient?>(page, "_client");
            var session = Access.Get<EmbySession?>(page, "_session");
            bool visible = Access.Get<Grid?>(page, "DetailView")?.Visibility == Visibility.Visible;
            if (!visible || item?.Id != metadataItem || !ReferenceEquals(client, metadataClient) || !ReferenceEquals(session, metadataSession))
            {
                pending?.Cancel(); pending = null; metadata = []; metadataItem = null; metadataClient = null; metadataSession = null; metadataFailed = false;
                if (visible && item != null && client != null && session != null)
                {
                    metadataItem = item.Id; metadataClient = client; metadataSession = session;
                    pending = new(); pending.CancelAfter(TimeSpan.FromSeconds(10));
                    _ = LoadMetadata(client, session, item.Id, pending);
                }
            }
            var actions = Access.Get<FrameworkElement?>(page, "DetailAllActions");
            if (actions?.Parent is StackPanel host)
            {
                if (root.Parent is Panel previous && !ReferenceEquals(previous, host)) previous.Children.Remove(root);
                int current = host.Children.IndexOf(root), at = host.Children.IndexOf(actions);
                if (current != at - 1 || current < 0)
                {
                    if (current >= 0) host.Children.Remove(root);
                    host.Children.Insert(host.Children.IndexOf(actions), root);
                }
            }
            badges.Clear(); rows.Children.Clear();
            root.Visibility = (item == null && detailItem == null) || !visible ? Visibility.Collapsed : Visibility.Visible;
            if (visible && detailItem != null) UpdateSiblingEditions(detailItem, session);
            else { siblingSection.Visibility = Visibility.Collapsed; renderedSiblingsItemId = null; }

            var choices = item is not null && client is not null && visible
                ? ResourceSourceInfo.SortVersions(VersionChoices(item.Id, client), id => MetadataFor(item.Id, client, id))
                : [];
            var versionButton = Access.Get<Button?>(page, "DetailSourceButton");
            if (versionButton != null) versionButton.Visibility = choices.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            if (item == null) return;

            MediaSourceInfo? source = null;
            string? savedId = ReadSavedSourceId(page, item.Id);
            if (item.Id == Item && ReferenceEquals(Client, client))
                source = savedId != null ? Sources.FirstOrDefault(s => s.Id == savedId) : Selected;
            string? wanted = savedId ?? source?.Id;
            var supplement = wanted != null
                ? metadata.FirstOrDefault(s => s.Id == wanted)
                : metadata.Length == 1
                    ? metadata[0]
                    : PlaybackSourcePolicy.SelectBestOriginal(metadata.Where(s => s.MediaStreams != null && s.MediaStreams.All(v => v != null)));
            if (source == null) source = supplement;

            var labels = ResourceSourceInfo.Describe(source, supplement, choices.Length == 1 ? item : null);
            string fmt = ResourceSourceInfo.FormatTag(source, supplement);
            string size = ResourceSourceInfo.SizeOrBitrate(source, supplement);
            string audio = ResourceSourceInfo.AudioHint(source, supplement);
            caption.Text = choices.Length > 1 && source != null ? $"当前选用资源（共 {choices.Length} 个版本）" : "资源信息";

            if (versionButton != null && choices.Length > 1)
            {
                var picked = wanted == null ? source : choices.FirstOrDefault(entry => entry.Id == wanted);
                if (picked == null) versionButton.Content = $"选择版本（{choices.Length}）";
                else
                {
                    var pickedLabels = ResourceSourceInfo.Describe(picked, MetadataFor(item.Id, client!, picked.Id));
                    string baseTitle = pickedLabels.Title($"版本 {Array.FindIndex(choices, entry => entry.Id == picked.Id) + 1}");
                    versionButton.Content = $"{baseTitle} · {choices.Length}版";
                }
            }
            if (labels.Resolution.Length > 0) Add("分辨率", labels.Resolution, 0xFF19719B);
            if (labels.Range.Length > 0) Add("格式", labels.Range, labels.Range == "杜比视界" ? 0xFF6850A4u : 0xFF178066u);
            if (labels.Codec.Length > 0) Add("编码", labels.Codec, 0xFF526372);
            if (fmt.Length > 0) Add("封装", fmt, 0xFF3E5668);
            if (size.Length > 0) Add("规格", size, 0xFF475569);
            if (audio.Length > 0) Add("音轨", audio, 0xFF4B5563);
            if (badges.Count == 0)
                rows.Children.Add(new TextBlock { Text = pending != null ? "正在读取资源资料…" : metadataFailed ? "资源资料暂不可用" : "服务器未提供资源规格", FontSize = 12, Opacity = .7 });
            else Arrange();
        }

        // Cross-item multi-version switcher: finds separate unmerged Emby items
        // sharing the same TMDB/IMDB work identity in the local search index.
        void UpdateSiblingEditions(EmbyItem current, EmbySession? session)
        {
            if (session == null || current.Type is not ("Movie" or "Series"))
            {
                siblingSection.Visibility = Visibility.Collapsed;
                renderedSiblingsItemId = null;
                return;
            }
            var work = ArtworkWorkIdentity.FromItem(current);
            if (work is null)
            {
                siblingSection.Visibility = Visibility.Collapsed;
                renderedSiblingsItemId = null;
                return;
            }
            var snapshot = Access.Call(page, "get__localSearchIndex") as LocalSearchIndexSnapshot;
            if (snapshot is null || snapshot.ServerId != session.ServerId || snapshot.UserId != session.UserId)
            {
                siblingSection.Visibility = Visibility.Collapsed;
                renderedSiblingsItemId = null;
                return;
            }
            var siblings = snapshot.Entries
                .Select(e => e.Item)
                .Where(it => it is not null && !string.IsNullOrWhiteSpace(it.Id)
                    && string.Equals(it.Type, current.Type, StringComparison.OrdinalIgnoreCase)
                    && ArtworkWorkIdentity.FromItem(it) is { } otherWork
                    && otherWork.Equals(work))
                .DistinctBy(it => it.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (siblings.Length <= 1)
            {
                siblingSection.Visibility = Visibility.Collapsed;
                renderedSiblingsItemId = null;
                return;
            }

            string renderKey = $"{current.Id}|{siblings.Length}|{ReferenceSurfaces.Dark(page)}";
            if (renderedSiblingsItemId == renderKey)
            {
                siblingSection.Visibility = Visibility.Visible;
                return;
            }
            renderedSiblingsItemId = renderKey;
            siblingRow.Children.Clear();
            siblingCaption.Text = $"同影片独立条目版本（共 {siblings.Length} 个，点击切换）";
            bool dark = ReferenceSurfaces.Dark(page);

            for (int i = 0; i < siblings.Length; i++)
            {
                var edition = siblings[i];
                bool isCurrent = string.Equals(edition.Id, current.Id, StringComparison.OrdinalIgnoreCase);
                string label = DescribeItemEdition(edition, i + 1);
                var btn = new Button
                {
                    Content = new TextBlock
                    {
                        Text = isCurrent ? $"✓ {label}" : label,
                        FontSize = 12.5,
                        FontWeight = isCurrent ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                        Foreground = DesktopVisuals.Brush(isCurrent ? (dark ? 0xFF10131Au : 0xFFFFFFFFu) : (dark ? 0xE6FFFFFFu : 0xFF1E293Bu)),
                    },
                    Padding = new Thickness(12, 6, 12, 6),
                    MinHeight = 32,
                    CornerRadius = new CornerRadius(16),
                    Background = DesktopVisuals.Brush(isCurrent ? (dark ? 0xF2FFFFFFu : 0xFF0284C7u) : (dark ? 0x26FFFFFFu : 0x160F172Au)),
                    BorderBrush = DesktopVisuals.Brush(isCurrent ? (dark ? 0xFFFFFFFFu : 0xFF0284C7u) : (dark ? 0x40FFFFFFu : 0x280F172Au)),
                    BorderThickness = new Thickness(1),
                };
                if (!isCurrent)
                {
                    var target = edition;
                    btn.Click += async (_, _) =>
                    {
                        try
                        {
                            btn.IsEnabled = false;
                            await (Task)Access.Call(page, "ShowDetailAsync", target, null, null, null, null)!;
                        }
                        catch { btn.IsEnabled = true; }
                    };
                }
                siblingRow.Children.Add(btn);
            }
            siblingSection.Visibility = Visibility.Visible;
        }

        static string DescribeItemEdition(EmbyItem item, int index)
        {
            var labels = ResourceSourceInfo.Describe(null, null, item);
            string spec = labels.Title("");
            string folder = "";
            if (!string.IsNullOrWhiteSpace(item.Path))
            {
                var segments = item.Path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length >= 2) folder = segments[^2];
            }
            if (spec.Length > 0 && folder.Length > 0 && !folder.Contains(spec, StringComparison.OrdinalIgnoreCase))
                return $"{spec} ({(folder.Length > 18 ? folder[..18] + "…" : folder)})";
            if (spec.Length > 0) return spec;
            if (folder.Length > 0) return folder.Length > 24 ? folder[..24] + "…" : folder;
            return $"资源 {index}";
        }

        async Task LoadMetadata(EmbyApiClient client, EmbySession session, string item, CancellationTokenSource cancellation)
        {
            try
            {
                var json = await new EmbyPeopleApi(client, session.UserId).Get($"Users/{Uri.EscapeDataString(session.UserId)}/Items/{Uri.EscapeDataString(item)}?Fields=MediaSources,MediaStreams", cancellation.Token);
                if (cancellation.IsCancellationRequested || !ReferenceEquals(pending, cancellation)) return;
                var sources = ResourceSourceInfo.ReadMetadata(json, item);
                if (ReferenceEquals(pending, cancellation)) metadata = sources;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { if (ReferenceEquals(pending, cancellation)) metadataFailed = true; }
            catch (Exception) { if (ReferenceEquals(pending, cancellation)) metadataFailed = true; }
            finally
            {
                if (ReferenceEquals(pending, cancellation)) { pending = null; Refresh(); }
                cancellation.Dispose();
            }
        }

        void Add(string label, string value, uint color)
        {
            var contents = new StackPanel { Orientation = Orientation.Horizontal };
            TextBlock Text(string text) => new() { Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = DesktopVisuals.Brush(0xFFFFFFFF) };
            contents.Children.Add(new Border { Background = DesktopVisuals.Brush(0xFF454B54), CornerRadius = new(6, 0, 0, 6), Padding = new(8, 4, 8, 4), Child = Text(label) });
            contents.Children.Add(new Border { Background = DesktopVisuals.Brush(color), CornerRadius = new(0, 6, 6, 0), Padding = new(8, 4, 8, 4), Child = Text(value) });
            badges.Add(new Border { CornerRadius = new(6), Child = contents });
        }

        bool arranging;
        void Arrange()
        {
            if (arranging || badges.Count == 0) return; arranging = true;
            try
            {
                foreach (var row in rows.Children.OfType<StackPanel>()) row.Children.Clear(); rows.Children.Clear();
                double width = root.ActualWidth > 0 ? root.ActualWidth : 360, used = 0; StackPanel? current = null;
                foreach (var badge in badges)
                {
                    badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity)); double next = badge.DesiredSize.Width;
                    if (current == null || used + 6 + next > width) { current = new() { Orientation = Orientation.Horizontal, Spacing = 6 }; rows.Children.Add(current); used = 0; }
                    current.Children.Add(badge); used += next + (used > 0 ? 6 : 0);
                }
            }
            finally { arranging = false; }
        }
    }
}
