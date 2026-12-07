using System.Collections;
using System.Reflection;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;

namespace Yingyu.Update;
public static class HomeCards
{
    static Type? cachedCardType;
    static PropertyInfo? cachedItemProp;
    static PropertyInfo? cachedLandscapeProp;
    static MethodInfo? cachedUpdateItemMethod;

    static void EnsureReflection(object page)
    {
        if (cachedCardType != null) return;
        cachedCardType = page.GetType().Assembly.GetType("EmbyDesktop.ViewModels.MediaCardViewModel", true)!;
        cachedItemProp = cachedCardType.GetProperty("Item")!;
        cachedLandscapeProp = cachedCardType.GetProperty("PreferLandscapeArtwork")!;
        cachedUpdateItemMethod = cachedCardType.GetMethod("UpdateItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    }

    public static void Update(object page, object collection, IReadOnlyList<EmbyItem> items, bool landscape)
    {
        EnsureReflection(page);
        var cards = (IList)collection;
        items = ResumeSync.DisplayItems(items, landscape);
        var excluded = Access.Get<HashSet<string>>(page, "_unavailableMediaKeys");
        var wanted = items.Where(i => !UnavailableMediaItemPolicy.IsExcluded(i, excluded)).ToArray();

        // Fast-path: identical sequence of IDs and orientation already loaded on Home.
        if (cards.Count == wanted.Length)
        {
            bool identical = true;
            for (int i = 0; i < wanted.Length; i++)
            {
                var c = cards[i]!;
                var cur = (EmbyItem)cachedItemProp!.GetValue(c)!;
                if (!string.Equals(cur.Id, wanted[i].Id, StringComparison.OrdinalIgnoreCase)
                    || (bool)cachedLandscapeProp!.GetValue(c)! != landscape)
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                for (int i = 0; i < wanted.Length; i++)
                {
                    var c = cards[i]!;
                    if (!ReferenceEquals(cachedItemProp!.GetValue(c), wanted[i]))
                        cachedUpdateItemMethod?.Invoke(c, [wanted[i]]);
                }
                return;
            }
        }

        var ids = wanted.Select(i => i.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        EmbyItem Item(object card) => (EmbyItem)cachedItemProp!.GetValue(card)!;
        for (int n = cards.Count - 1; n >= 0; n--) if (!ids.Contains(Item(cards[n]!).Id))
        {
            AndroidCacheCards.Viewport(cards[n]!, false, false);
            cards.RemoveAt(n);
        }
        var existing = cards.Cast<object>().ToDictionary(c => Item(c).Id, StringComparer.OrdinalIgnoreCase);
        var cardType = cachedCardType!;
        int index = 0;
        foreach (var item in wanted)
        {
            if (existing.TryGetValue(item.Id, out var card) && (bool)cachedLandscapeProp!.GetValue(card)! == landscape)
            {
                cachedUpdateItemMethod?.Invoke(card, [item]);
                int oldIndex = cards.IndexOf(card);
                if (oldIndex != index) Access.Call(collection, "Move", oldIndex, index);
            }
            else
            {
                if (card != null) { AndroidCacheCards.Viewport(card, false, false); cards.Remove(card); }
                card = Activator.CreateInstance(cardType)!;
                cachedItemProp!.SetValue(card, item);
                cachedLandscapeProp!.SetValue(card, landscape);
                cards.Insert(index, card);
            }
            index++;
        }
        CachedArtwork.Enqueue(page, cards);
        if (page is FrameworkElement element)
            element.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => AndroidCacheCards.Reconcile(page));
    }
}


