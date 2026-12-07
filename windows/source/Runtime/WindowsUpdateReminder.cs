using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Yingyu.Update;

internal sealed class WindowsUpdateReminder
{
    sealed record Preferences(DateOnly? CheckedDay = null, Version? SkippedVersion = null);

    static readonly ConditionalWeakTable<FrameworkElement, WindowsUpdateReminder> Instances = new();
    static readonly Lazy<Preferences> Stored = new(Read);
    static readonly Lazy<Task> CacheCleanup = new(WindowsUpdateDownload.PruneInstalledAsync);
    static Preferences? preferences;
    static string PreferencesPath => Path.Combine(CachePaths.UserDataRoot, "desktop-update-reminders.json");

    readonly FrameworkElement page;
    readonly PropertyInfo? playbackActive;
    readonly DispatcherQueueTimer timer;
    Window? window;
    DateOnly? openedDay;
    DateOnly? pendingDay;
    WindowsReleaseCheck.Release? pending;
    bool busy;

    internal static void Attach(FrameworkElement page)
    {
        _ = CacheCleanup.Value;
        Instances.GetValue(page, p => new(p));
    }

    WindowsUpdateReminder(FrameworkElement page)
    {
        this.page = page;
        playbackActive = page.GetType().GetProperty("IsPlaybackActive",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        timer = page.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => _ = CheckOrShow();
        page.Loaded += (_, _) => Bind();
        page.Unloaded += (_, _) => Unbind();
        if (page.IsLoaded) Bind();
    }

    void Bind()
    {
        if (window is not null || DesktopWindowSurface.FindMainWindow() is not { } owner) return;
        window = owner;
        owner.Activated += Activated;
        if (IsForeground()) Opened();
    }

    void Unbind()
    {
        timer.Stop();
        if (window is { } owner) owner.Activated -= Activated;
        window = null;
    }

    void Activated(object sender, WindowActivatedEventArgs args)
    {
        if (args.WindowActivationState == WindowActivationState.Deactivated) timer.Stop();
        else Opened();
    }

    void Opened()
    {
        openedDay = DateOnly.FromDateTime(DateTime.Now);
        if (pendingDay != openedDay) pending = null;
        timer.Start();
    }

    bool IsForeground() => window is { } owner && page.IsLoaded
        && WinRT.Interop.WindowNative.GetWindowHandle(owner) == GetForegroundWindow();

    async Task CheckOrShow()
    {
        if (busy || openedDay is not { } day || !IsForeground()) return;
        busy = true;
        try
        {
            preferences ??= Stored.Value;
            if (preferences.CheckedDay != day)
            {
                Save(preferences with { CheckedDay = day });
                var release = await WindowsReleaseCheck.Check();
                if (openedDay == day && release is { Installer: not null } &&
                    (preferences.SkippedVersion is null || release.Version > preferences.SkippedVersion))
                {
                    pendingDay = day;
                    pending = release;
                }
            }
            if (pending is not { } offer || !IsForeground() || page.XamlRoot is not { } root) return;
            if (VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(popup => popup.IsOpen)
                || playbackActive?.GetValue(page) is true)
            {
                timer.Start();
                return;
            }
            pending = null;
            var dialog = CreateDialog(root, offer);
            switch (await ModalProtection.Show(dialog))
            {
                case ContentDialogResult.Primary when page.IsLoaded:
                    DesktopSettings.OpenUpdate(page, offer);
                    break;
                case ContentDialogResult.Secondary:
                    Save(preferences with { SkippedVersion = offer.Version });
                    break;
            }
        }
        catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or
            UnauthorizedAccessException or InvalidOperationException or OperationCanceledException or
            JsonException or FormatException or System.Security.Cryptography.CryptographicException or
            KeyNotFoundException or COMException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update", $"stage=daily-reminder; reason={WindowsReleaseCheck.FailureCode(error)}");
        }
        finally
        {
            busy = false;
            if (openedDay != day && IsForeground()) timer.Start();
        }
    }

    internal static ContentDialog CreateDialog(XamlRoot root, WindowsReleaseCheck.Release offer)
    {
        var notes = offer.Announcement;
        bool dark = ReferenceSurfaces.Dark(root.Content as FrameworkElement);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light,
            Title = "检测到新版本",
            Content = new ScrollViewer
            {
                MaxHeight = 300,
                Content = new TextBlock
                {
                    Text = $"映屿 Windows {offer.Version} 已发布。" +
                        (notes.Length == 0 ? "" : "\n\n" + notes),
                    TextWrapping = TextWrapping.Wrap
                }
            },
            PrimaryButtonText = "前往更新",
            SecondaryButtonText = "当前版本不再提示",
            CloseButtonText = "稍后提醒",
            DefaultButton = ContentDialogButton.Close
        };
        if (DesktopTheme.Options.CinemaMode && !new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            var palette = DesktopThemePalette.Resolve(DesktopTheme.Options, dark);
            dialog.DefaultButton = ContentDialogButton.None;
            var closeStyle = new Style(typeof(Button));
            closeStyle.Setters.Add(new Setter(Control.BackgroundProperty, DesktopVisuals.Brush(palette.Selection)));
            closeStyle.Setters.Add(new Setter(Control.ForegroundProperty, DesktopVisuals.Brush(palette.Text)));
            dialog.CloseButtonStyle = closeStyle;
            dialog.Opened += (_, _) => UiElements.Descendants(dialog).OfType<Button>()
                .FirstOrDefault(button => button.Name == "CloseButton")?.Focus(FocusState.Programmatic);
        }
        return dialog;
    }

    static Preferences Read()
    {
        try
        {
            var path = PreferencesPath;
            if (new FileInfo(path) is { Exists: true, Length: <= 4096 })
                return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    static void Save(Preferences value)
    {
        preferences = value;
        try
        {
            string path = PreferencesPath;
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(value));
                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            PlaybackTransport.Write("Warning", "Windows.Update", $"stage=save-reminder; reason={WindowsReleaseCheck.FailureCode(error)}");
        }
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();
}
