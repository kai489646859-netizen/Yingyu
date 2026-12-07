using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Yingyu.Update;

// Local per-account remark storage & post-login management for all saved PC accounts.
// Keyed strictly by ServerProfile.Id; never stores tokens, passwords, or server credentials.
internal static class DesktopAccountRemarks
{
    static string FilePath => Path.Combine(CachePaths.UserDataRoot, "account-remarks.json");
    static readonly object Gate = new();
    static Dictionary<string, string>? cached;
    static readonly ConditionalWeakTable<FrameworkElement, SettingsSectionHost> SettingsHosts = new();

    static Dictionary<string, string> Store()
    {
        lock (Gate)
        {
            if (cached != null) return cached;
            cached = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                if (new FileInfo(FilePath) is { Exists: true, Length: <= 262144 })
                {
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
                    if (loaded != null)
                    {
                        foreach (var pair in loaded)
                        {
                            if (string.IsNullOrWhiteSpace(pair.Key)) continue;
                            string cleaned = Sanitize(pair.Value);
                            if (cleaned.Length > 0) cached[pair.Key] = cleaned;
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
            return cached;
        }
    }

    static string Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        string trimmed = value.Trim().Replace("\r", "").Replace("\n", " ");
        return trimmed.Length > 40 ? trimmed[..40] : trimmed;
    }

    internal static string? Get(string? profileId)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return null;
        lock (Gate)
        {
            return Store().TryGetValue(profileId, out var remark) && remark.Length > 0 ? remark : null;
        }
    }

    internal static string DisplayFor(ServerProfile profile)
        => Get(profile.Id) ?? profile.DisplayName;

    internal static bool Save(string profileId, string? rawRemark)
    {
        if (string.IsNullOrWhiteSpace(profileId)) return false;
        string cleaned = Sanitize(rawRemark);
        Dictionary<string, string> snapshot;
        lock (Gate)
        {
            var map = Store();
            if (cleaned.Length == 0) map.Remove(profileId);
            else map[profileId] = cleaned;
            snapshot = new Dictionary<string, string>(map, StringComparer.Ordinal);
        }
        string temp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(temp, JsonSerializer.Serialize(snapshot));
            File.Move(temp, FilePath, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    static T? TryFind<T>(object page, string name) where T : class
    {
        var type = page.GetType();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        if (type.GetField(name, flags)?.GetValue(page) is T fieldValue) return fieldValue;
        if (type.GetProperty(name, flags)?.GetValue(page) is T propValue) return propValue;
        return (page as FrameworkElement)?.FindName(name) as T;
    }

    static IEnumerable<ServerProfile>? TryProfiles(object page)
    {
        var type = page.GetType();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        if (type.GetMethod("get_ServerProfiles", flags)?.Invoke(page, null) is IEnumerable<ServerProfile> list) return list;
        return type.GetProperty("ServerProfiles", flags)?.GetValue(page) as IEnumerable<ServerProfile>;
    }

    internal static void ApplyLabels(object page)
    {
        if (TryProfiles(page) is not { } profiles) return;
        var list = profiles.ToList();

        // Sync active account heading in top-right account panel.
        string? activeId = TryFind<string>(page, "_activeProfileId");
        if (!string.IsNullOrWhiteSpace(activeId) && list.FirstOrDefault(p => p.Id == activeId) is { } activeProfile
            && TryFind<TextBlock>(page, "AccountPanelUserText") is { } headerText)
        {
            string? remark = Get(activeProfile.Id);
            headerText.Text = remark != null
                ? $"{remark}（{activeProfile.Session.UserName}）"
                : activeProfile.Session.UserName;
        }

        // Sync saved account quick-switch buttons while preserving AccountAvatars PersonPicture rows.
        if (TryFind<StackPanel>(page, "ProfileQuickSwitchPanel") is { } panel)
        {
            foreach (var button in UiElements.Descendants(panel).OfType<Button>())
            {
                if (button.Tag is not string id || list.FirstOrDefault(p => p.Id == id) is not { } profile) continue;
                string? remark = Get(profile.Id);
                if (remark is null) continue;
                var firstText = UiElements.Descendants(button).OfType<TextBlock>().FirstOrDefault();
                if (firstText is not null)
                    firstText.Text = remark;
            }
        }

        if (page is FrameworkElement fe && SettingsHosts.TryGetValue(fe, out var host))
            host.Refresh();
    }

    internal static async Task EditAsync(FrameworkElement page, ServerProfile profile)
    {
        if (page.XamlRoot is not { } xamlRoot) return;
        string current = Get(profile.Id) ?? "";
        var input = new TextBox
        {
            Header = "账户备注名称",
            Text = current,
            PlaceholderText = "例如：家里主力服 / 客厅 / 动漫服（留空恢复默认）",
            MaxLength = 40,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        var body = new StackPanel { Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = $"原账号：{profile.DisplayName}",
            Opacity = 0.78,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
        });
        body.Children.Add(input);
        body.Children.Add(new TextBlock
        {
            Text = "备注仅保存在本机，用于区分多个账户，不会修改服务器用户名或登录凭据。",
            Opacity = 0.65,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
        });

        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = "修改账户备注",
            Content = body,
            PrimaryButtonText = "保存",
            SecondaryButtonText = current.Length > 0 ? "恢复默认" : null,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = page.ActualTheme,
        };

        bool submittedByEnter = false;
        input.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                submittedByEnter = true;
                dialog.Hide();
            }
        };

        ContentDialogResult result;
        try { result = await dialog.ShowAsync(); }
        catch { return; }

        if (result == ContentDialogResult.None && !submittedByEnter) return;
        string? nextValue = result == ContentDialogResult.Secondary ? "" : input.Text;
        if (!Save(profile.Id, nextValue))
        {
            Access.Call(page, "ShowOperationFeedback", "账户备注保存失败，请重试。", InfoBarSeverity.Error);
            return;
        }
        Access.Call(page, "RefreshAccountPanel");
        ApplyLabels(page);
        string msg = string.IsNullOrWhiteSpace(nextValue)
            ? $"已恢复默认名称：{profile.DisplayName}"
            : $"已更新账户备注：{Sanitize(nextValue)}";
        Access.Call(page, "ShowOperationFeedback", msg, InfoBarSeverity.Success);
    }

    internal static void BindSettings(FrameworkElement page)
    {
        if (SettingsHosts.TryGetValue(page, out var existing))
        {
            existing.Refresh();
            return;
        }
        if (TryFind<Border>(page, "AccountSettingsSection") is not { Child: FrameworkElement original } border) return;
        StackPanel container;
        if (original is StackPanel panel)
        {
            container = panel;
        }
        else
        {
            border.Child = null;
            container = new StackPanel { Spacing = 10 };
            container.Children.Add(original);
            border.Child = container;
        }
        var host = new SettingsSectionHost(page, container);
        SettingsHosts.Add(page, host);
        host.Refresh();
    }

    sealed class SettingsSectionHost
    {
        readonly FrameworkElement _page;
        readonly StackPanel _list = new() { Spacing = 8 };
        readonly TextBlock _empty = new() { Text = "当前暂无已保存账户。", FontSize = 13, Opacity = 0.72 };
        readonly Border _card;
        bool _subscribed;

        internal SettingsSectionHost(FrameworkElement page, StackPanel parent)
        {
            _page = page;
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = "已保存账户备注管理",
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            });
            content.Children.Add(new TextBlock
            {
                Text = "登录后可随时为本机所有已保存账户设置或修改备注，便于多服切换辨认。",
                FontSize = 12.5,
                Opacity = 0.74,
                TextWrapping = TextWrapping.Wrap,
            });
            content.Children.Add(_empty);
            content.Children.Add(_list);
            _card = new Border
            {
                Name = "DesktopAccountRemarksCard",
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(16, 14, 16, 14),
                Margin = new Thickness(0, 12, 0, 0),
                Child = content,
            };
            parent.Children.Add(_card);
            EnsureCollectionWatch();
        }

        void EnsureCollectionWatch()
        {
            if (_subscribed) return;
            if (TryProfiles(_page) is ObservableCollection<ServerProfile> profiles)
            {
                _subscribed = true;
                profiles.CollectionChanged += (_, _) => _page.DispatcherQueue.TryEnqueue(Refresh);
            }
        }

        internal void Refresh()
        {
            EnsureCollectionWatch();
            var palette = ReferenceSurfaces.Palette(_page);
            bool dark = ReferenceSurfaces.Dark(_page);
            _card.Background = DesktopVisuals.Brush(dark ? 0x16FFFFFFu : 0x0A0F172Au);
            _card.BorderBrush = DesktopVisuals.Brush(dark ? 0x26FFFFFFu : 0x240F172Au);

            var profiles = TryProfiles(_page)?.ToList() ?? [];
            string? activeId = TryFind<string>(_page, "_activeProfileId");
            _list.Children.Clear();
            _empty.Visibility = profiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (var profile in profiles)
            {
                string? remark = Get(profile.Id);
                bool isCurrent = !string.IsNullOrEmpty(activeId) && profile.Id == activeId;
                var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(12, 10, 12, 10) };
                row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                string titleText = remark != null ? remark : profile.DisplayName;
                if (isCurrent) titleText += "（当前登录）";
                info.Children.Add(new TextBlock
                {
                    Text = titleText,
                    FontSize = 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                info.Children.Add(new TextBlock
                {
                    Text = remark != null ? $"原账号：{profile.DisplayName}" : "未设置备注（点击右侧可自定义）",
                    FontSize = 12,
                    Opacity = 0.72,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
                var editBtn = new Button
                {
                    Content = "修改备注",
                    Padding = new Thickness(12, 6, 12, 6),
                    MinHeight = 32,
                    CornerRadius = new CornerRadius(10),
                    Foreground = DesktopVisuals.Brush(palette.Text),
                };
                DesktopLiquidGlass.Apply(editBtn, palette, GlassButtonVariant.Neutral, dark, borderThickness: 1.1);
                var captured = profile;
                editBtn.Click += async (_, _) => await EditAsync(_page, captured);
                actions.Children.Add(editBtn);

                if (remark != null)
                {
                    var clearBtn = new Button
                    {
                        Content = "恢复默认",
                        Padding = new Thickness(10, 6, 10, 6),
                        MinHeight = 32,
                        CornerRadius = new CornerRadius(10),
                        Foreground = DesktopVisuals.Brush(palette.Secondary),
                    };
                    DesktopLiquidGlass.Apply(clearBtn, palette, GlassButtonVariant.Neutral, dark, borderThickness: 1.0);
                    clearBtn.Click += (_, _) =>
                    {
                        if (Save(captured.Id, ""))
                        {
                            Access.Call(_page, "RefreshAccountPanel");
                            ApplyLabels(_page);
                            Access.Call(_page, "ShowOperationFeedback", $"已恢复默认名称：{captured.DisplayName}", InfoBarSeverity.Success);
                        }
                    };
                    actions.Children.Add(clearBtn);
                }

                row.Children.Add(info);
                Grid.SetColumn(actions, 1);
                row.Children.Add(actions);

                _list.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Background = DesktopVisuals.Brush(dark ? 0x12FFFFFFu : 0xD8FFFFFFu),
                    BorderBrush = DesktopVisuals.Brush(dark ? 0x20FFFFFFu : 0x1E0F172Au),
                    BorderThickness = new Thickness(1),
                    Child = row,
                });
            }
        }
    }
}
