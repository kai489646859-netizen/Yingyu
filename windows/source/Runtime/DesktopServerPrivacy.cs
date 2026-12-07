using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using EmbyDesktop.Core.Models;
using EmbyDesktop.Core.Services;

namespace Yingyu.Update;

internal static class DesktopServerPrivacy
{
    static string RecordPath => Path.Combine(CachePaths.UserDataRoot, "server-line-pin.bin");
    internal static bool Enabled => File.Exists(RecordPath);
    static readonly ConditionalWeakTable<FrameworkElement, Controls> Pages = new();

    internal static void Bind(FrameworkElement page)
    {
        if (Pages.TryGetValue(page, out var existing)) { existing.Refresh(); return; }
        if (Access.Get<Border?>(page, "AccountSettingsSection") is not { Child: FrameworkElement original } border) return;
        if (original is StackPanel section)
            Pages.GetValue(page, _ => new Controls(page, section)).Refresh();
        else
        {
            border.Child = null;
            var wrapper = new StackPanel { Spacing = 10 };
            wrapper.Children.Add(original);
            border.Child = wrapper;
            Pages.GetValue(page, _ => new Controls(page, wrapper)).Refresh();
        }
    }

    sealed class Controls
    {
        readonly FrameworkElement _page;
        readonly ToggleSwitch _configure = new() { Header = "隐藏 Emby 服务器地址", OnContent = "开启", OffContent = "关闭" };
        readonly Button _reveal = new() { Content = "验证后查看服务器地址" };
        readonly TextBlock _hidden = new() { Text = "服务器地址已隐藏" };
        bool _syncing;

        internal Controls(FrameworkElement page, StackPanel section)
        {
            _page = page;
            var actions = new StackPanel { Spacing = 8, Margin = new Thickness(0, 12, 0, 0) };
            actions.Children.Add(_hidden); actions.Children.Add(_configure); actions.Children.Add(_reveal);
            var address = Access.Get<TextBlock?>(page, "ActiveServerAddressText");
            int index = address is null ? -1 : section.Children.IndexOf(address);
            section.Children.Insert(index >= 0 ? index + 1 : section.Children.Count, actions);
            _configure.Toggled += async (_, _) =>
            {
                if (_syncing || _configure.IsOn == Enabled || _page.XamlRoot is not { } root) return;
                Refresh();
                _configure.IsEnabled = false;
                try { await Open(root, null); }
                finally { Refresh(); _configure.IsEnabled = true; }
            };
            _reveal.Click += async (_, _) =>
            {
                if (_page.XamlRoot is not { } root || Selected() is not { } selected) return;
                _reveal.IsEnabled = false;
                try { await Open(root, selected); }
                finally { Refresh(); }
            };
        }

        string? Selected() =>
            (Access.Get<ComboBox?>(_page, "ServerProfileCombo")?.SelectedItem as ServerProfile)?.Session.ServerUrl
            ?? Access.Get<EmbySession?>(_page, "_session")?.ServerUrl;

        internal void Refresh()
        {
            bool hidden = Enabled;
            _syncing = true;
            try { _configure.IsOn = hidden; }
            finally { _syncing = false; }
            _hidden.Visibility = _reveal.Visibility = hidden ? Visibility.Visible : Visibility.Collapsed;
            _reveal.IsEnabled = Selected() is not null;
            foreach (string name in new[] { "ActiveServerAddressText", "AccountPanelServerText" })
                if (Access.Get<TextBlock?>(_page, name) is { } text)
                    text.Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    static byte[] Derive(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, 120000, HashAlgorithmName.SHA256, 32);
    static bool Valid(string pin) => pin.Length == 6 && pin.All(c => c is >= '0' and <= '9');

    static bool Verify(string pin)
    {
        if (!Valid(pin) || new FileInfo(RecordPath).Length != 48) return false;
        byte[] record = File.ReadAllBytes(RecordPath);
        return record.Length == 48 && CryptographicOperations.FixedTimeEquals(Derive(pin, record[..16]), record.AsSpan(16));
    }

    static void Enable(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        string path = RecordPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CacheLayout.RejectLinks(path);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(salt);
                file.Write(Derive(pin, salt));
                file.Flush(true);
            }
            File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }

    static async Task Open(XamlRoot root, string? address)
    {
        bool enabling = !Enabled && address is null;
        var pin = new PasswordBox { Header = "二级密码", MaxLength = 6, PasswordRevealMode = PasswordRevealMode.Hidden };
        var second = new PasswordBox { Header = "再输入一次", MaxLength = 6, PasswordRevealMode = PasswordRevealMode.Hidden };
        var notice = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 9 };
        body.Children.Add(pin); if (enabling) body.Children.Add(second); body.Children.Add(notice);
        var dialog = new ContentDialog { XamlRoot = root, Title = address is not null ? "查看服务器地址"
            : enabling ? "开启服务器地址保护" : "关闭服务器地址保护", PrimaryButtonText = "确认", CloseButtonText = "取消", Content = body };
        bool busy = false, reveal = false;
        dialog.Closing += (_, args) => { if (busy) args.Cancel = true; };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var hold = args.GetDeferral();
            busy = true; dialog.IsPrimaryButtonEnabled = false;
            string value = pin.Password;
            try
            {
                if (!Valid(value)) { notice.Text = "请输入 6 位数字"; args.Cancel = true; return; }
                if (enabling && value != second.Password)
                { notice.Text = "两次密码不一致"; args.Cancel = true; return; }
                bool ok = await Task.Run(() =>
                {
                    if (enabling) { Enable(value); return true; }
                    if (!Verify(value)) return false;
                    if (address is null) File.Delete(RecordPath);
                    return true;
                });
                if (!ok) { notice.Text = "密码不正确"; args.Cancel = true; return; }
                reveal = address is not null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            { notice.Text = "暂时无法读取或保存保护设置"; args.Cancel = true; }
            finally { busy = false; dialog.IsPrimaryButtonEnabled = true; hold.Complete(); }
        };
        await ModalProtection.Show(dialog);
        if (reveal)
            await ModalProtection.Show(new ContentDialog { XamlRoot = root, Title = "服务器地址",
                Content = new TextBlock { Text = address, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "关闭" });
    }
}
