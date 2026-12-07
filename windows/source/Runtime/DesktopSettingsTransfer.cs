using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Yingyu.Update;

/// Complete sanitized desktop settings backup/restore (JSON).
/// Strictly excludes server addresses, accounts, tokens, and privacy PINs.
internal static class DesktopSettingsTransfer
{
    const string SchemaVersion = "yingyu-desktop-settings-v1";

    sealed record SettingsBackup(
        string Schema,
        string ExportedAtUtc,
        DesktopThemeOptions Theme,
        int VideoCacheLimitGB,
        AndroidImageOptions? ImagePolicy);

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    internal static UIElement CreateTransferRow(Func<IntPtr> windowHandle, Action<string> report, Action onImported)
    {
        var exportBtn = new Button { Content = "导出完整设置" };
        var importBtn = new Button { Content = "导入设置" };

        exportBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileSavePicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = $"Yingyu-PC-Settings-{DateTime.Now:yyyyMMdd}",
                };
                picker.FileTypeChoices.Add("JSON 设置备份", [".json"]);
                IntPtr hwnd = windowHandle();
                if (hwnd != IntPtr.Zero) InitializeWithWindow.Initialize(picker, hwnd);
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;

                var backup = new SettingsBackup(
                    SchemaVersion,
                    DateTime.UtcNow.ToString("O"),
                    DesktopTheme.Options.Validate(),
                    VideoCacheSettings.LimitGB,
                    AndroidCacheRuntime.Options.Validate());
                string json = JsonSerializer.Serialize(backup, JsonOptions);
                await File.WriteAllTextAsync(file.Path, json);
                report("已导出完整设置（不含账号与服务器地址）。");
            }
            catch (Exception error)
            {
                report("导出设置失败：" + error.GetType().Name);
            }
        };

        importBtn.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                };
                picker.FileTypeFilter.Add(".json");
                IntPtr hwnd = windowHandle();
                if (hwnd != IntPtr.Zero) InitializeWithWindow.Initialize(picker, hwnd);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                var info = new FileInfo(file.Path);
                if (!info.Exists || info.Length == 0 || info.Length > 512 * 1024)
                {
                    report("设置文件无效或超过大小限制。");
                    return;
                }
                string text = await File.ReadAllTextAsync(file.Path);
                var backup = JsonSerializer.Deserialize<SettingsBackup>(text, JsonOptions);
                if (backup is null || !string.Equals(backup.Schema, SchemaVersion, StringComparison.Ordinal) || backup.Theme is null)
                {
                    report("未识别的映屿 PC 设置备份格式。");
                    return;
                }
                DesktopTheme.SaveOptions(backup.Theme.Validate());
                if (VideoCacheSettings.Choices.ContainsKey(backup.VideoCacheLimitGB))
                    VideoCacheSettings.Configure(backup.VideoCacheLimitGB);
                if (backup.ImagePolicy is not null)
                    AndroidCacheRuntime.Save(backup.ImagePolicy);
                onImported();
                report("已导入完整设置并立即生效。");
            }
            catch (Exception error)
            {
                report("导入设置失败：" + error.GetType().Name);
            }
        };

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { exportBtn, importBtn },
        };
    }
}
