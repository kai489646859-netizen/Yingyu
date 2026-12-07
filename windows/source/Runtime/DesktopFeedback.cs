using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Yingyu.LogCenter;

namespace Yingyu.Update;

internal static class DesktopFeedback
{
    internal static async Task Show(XamlRoot root, Func<IReadOnlyList<LogRow>> snapshot)
        => await ModalProtection.Show(CreateDialog(root, snapshot));

    internal static ContentDialog CreateDialog(XamlRoot root, Func<IReadOnlyList<LogRow>> snapshot)
    {
        var categories = new ComboBox { Header = "问题类型", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string value in new[] { "播放异常", "更新问题", "登录问题", "字幕问题", "音频问题", "弹幕问题", "界面与操作", "功能建议", "其他" })
            categories.Items.Add(value);
        categories.SelectedIndex = categories.Items.Count - 1;
        var description = new TextBox { Header = "问题描述", AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxLength = 2000, PlaceholderText = "描述问题、复现步骤或改进建议" };
        var runtime = new CheckBox { Content = "附加软件运行日志" };
        var mpv = new CheckBox { Content = "附加播放诊断日志" };
        var device = new CheckBox { Content = "附加设备及解码信息" };
        var attach = new Button { Content = "添加问题截图" };
        var remove = new Button { Content = "移除截图", Visibility = Visibility.Collapsed };
        var image = new Image { MaxHeight = 140, Visibility = Visibility.Collapsed };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var fields = new StackPanel { Spacing = 8 };
        foreach (var item in new UIElement[] { categories, description, runtime, mpv, device,
            new TextBlock { Text = "附加资料由你选择，公开前请检查预览中的隐私信息。", TextWrapping = TextWrapping.Wrap }, attach, remove })
            fields.Children.Add(item);
        var text = new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var copy = new Button { Content = "复制文字" };
        var github = new Button { Content = "复制并前往 GitHub", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var save = new Button { Content = "导出 TXT" };
        var saveImage = new Button { Content = "保存截图", Visibility = Visibility.Collapsed };
        var edit = new Button { Content = "继续编辑" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(copy); actions.Children.Add(save); actions.Children.Add(saveImage);
        bool canUpload = YingyuServices.Origin is not null;
        var publicDescription = new TextBlock { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
        var channelNotice = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Text = canUpload
                ? "提交后，任何人都能看到公开的问题描述。日志、截图和其他诊断资料仅维护者可见。"
                : "GitHub Issue 和附件公开可见。请检查隐私信息后，在浏览器登录并粘贴反馈或添加导出的附件。" };
        var preview = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 10 };
        if (canUpload)
        {
            preview.Children.Add(new TextBlock { Text = "将公开到 GitHub 的问题描述" });
            preview.Children.Add(publicDescription);
            preview.Children.Add(new TextBlock { Text = "私有收件箱预览" });
        }
        preview.Children.Add(text);
        var previewActions = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        previewActions.Children.Add(channelNotice);
        if (!canUpload) previewActions.Children.Add(github);
        previewActions.Children.Add(actions);
        previewActions.Children.Add(edit);
        body.Children.Add(fields); body.Children.Add(preview); body.Children.Add(image); body.Children.Add(previewActions); body.Children.Add(status);
        var scroll = new ScrollViewer { Content = body, MaxHeight = 550, MaxWidth = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var dialog = new ContentDialog { XamlRoot = root, Title = "问题反馈", CloseButtonText = "关闭",
            PrimaryButtonText = "预览反馈", IsPrimaryButtonEnabled = false, Content = scroll };
        if (DesktopTheme.Options.CinemaMode)
        {
            foreach (bool dark in new[] { true, false })
            {
                var palette = DesktopThemePalette.Resolve(DesktopTheme.Options, dark);
                var checkedFill = DesktopVisuals.Brush(palette.Accent);
                var checkedGlyph = DesktopVisuals.Brush(dark ? 0xFF1E222Bu : 0xFFFFFFFFu);
                var resources = new ResourceDictionary();
                foreach (string state in new[] { "", "PointerOver", "Pressed" })
                {
                    resources["CheckBoxCheckBackgroundFillChecked" + state] = checkedFill;
                    resources["CheckBoxCheckBackgroundStrokeChecked" + state] = checkedFill;
                    resources["CheckBoxCheckGlyphForegroundChecked" + state] = checkedGlyph;
                }
                dialog.Resources.ThemeDictionaries[dark ? "Dark" : "Light"] = resources;
            }
        }

        string? draft = null, id = null;
        byte[]? screenshot = null;
        bool picking = false, sending = false, saving = false, sent = false;
        bool Busy() => picking || sending || saving;
        void Refresh()
        {
            bool idle = !Busy();
            dialog.IsPrimaryButtonEnabled = idle && !sent
                && (draft is null ? description.Text.Trim().EnumerateRunes().Take(3).Count() == 3
                    : canUpload && !string.IsNullOrWhiteSpace(publicDescription.Text));
            copy.IsEnabled = github.IsEnabled = save.IsEnabled = saveImage.IsEnabled = idle;
            edit.IsEnabled = idle && !sent;
        }
        description.TextChanged += (_, _) => Refresh();
        remove.Click += (_, _) => { screenshot = null; image.Source = null; image.Visibility = remove.Visibility = Visibility.Collapsed; status.Text = ""; };
        attach.Click += async (_, _) =>
        {
            if (Busy()) return;
            picking = true; attach.IsEnabled = remove.IsEnabled = false; Refresh();
            try
            {
                var picker = new FileOpenPicker();
                foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".webp" }) picker.FileTypeFilter.Add(extension);
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId));
                if (await picker.PickSingleFileAsync() is not { } file) return;
                using var original = await file.OpenReadAsync();
                using var jpeg = await EncodeScreenshot(original);
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(jpeg);
                jpeg.Seek(0);
                using var reader = new DataReader(jpeg.GetInputStreamAt(0));
                uint size = (uint)jpeg.Size;
                if (await reader.LoadAsync(size) != size) throw new IOException();
                var bytes = new byte[size]; reader.ReadBytes(bytes);
                screenshot = bytes; image.Source = bitmap; image.Visibility = remove.Visibility = Visibility.Visible;
                status.Text = "请确认截图画面中没有私人信息。";
            }
            catch (Exception error) when (error is IOException or COMException or InvalidOperationException or UnauthorizedAccessException)
            { status.Text = "无法读取截图，请重新选择。"; }
            finally { picking = false; attach.IsEnabled = remove.IsEnabled = true; Refresh(); }
        };
        edit.Click += (_, _) =>
        {
            draft = id = null; publicDescription.Text = ""; fields.Visibility = Visibility.Visible;
            preview.Visibility = previewActions.Visibility = Visibility.Collapsed;
            dialog.Title = "问题反馈"; status.Text = "";
            dialog.PrimaryButtonText = "预览反馈"; Refresh();
            scroll.ChangeView(null, 0, null, true);
        };
        void Copy(string report)
        {
            var clip = new DataPackage();
            clip.SetText(report);
            Clipboard.SetContent(clip);
        }
        copy.Click += (_, _) =>
        {
            if (draft is null || Busy()) return;
            try { Copy(draft); status.Text = "已复制反馈文字。"; }
            catch (COMException) { status.Text = "无法复制，可选中反馈文字手动复制。"; }
        };
        github.Click += async (_, _) =>
        {
            if (draft is null || Busy()) return;
            try { Copy(draft); }
            catch (COMException) { status.Text = "无法复制，可选中反馈文字手动复制。"; return; }
            saving = true; Refresh();
            try
            {
                string bodyText = Uri.EscapeDataString($"平台：Windows\n映屿版本：{WindowsReleaseCheck.InstalledVersion}\n\n");
                var uri = new Uri($"https://github.com/{WindowsReleaseCheck.Repository}/issues/new?title=%5BWindows%5D%20&body={bodyText}");
                bool opened = await Windows.System.Launcher.LaunchUriAsync(uri);
                status.Text = opened ? "已复制反馈。请在 GitHub 登录后粘贴到 Issue 正文。"
                    : "已复制反馈。浏览器打开失败，可重试或导出文件。";
            }
            catch (Exception error) when (error is COMException or InvalidOperationException)
            { status.Text = "已复制反馈。浏览器打开失败，可重试或导出文件。"; }
            finally { saving = false; Refresh(); }
        };
        async Task Save(bool picture)
        {
            if (draft is null || Busy() || (picture && screenshot is null)) return;
            byte[] data = picture ? screenshot! : Encoding.UTF8.GetBytes(draft);
            saving = true; Refresh();
            try
            {
                var picker = new FileSavePicker { SuggestedStartLocation = PickerLocationId.Downloads,
                    SuggestedFileName = picture ? "映屿反馈截图" : "映屿反馈" };
                picker.FileTypeChoices.Add(picture ? "JPEG 截图" : "反馈文字", [picture ? ".jpg" : ".txt"]);
                WinRT.Interop.InitializeWithWindow.Initialize(picker,
                    Microsoft.UI.Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId));
                if (await picker.PickSaveFileAsync() is not { } file) { status.Text = "已取消保存。"; return; }
                using (var destination = await file.OpenStreamForWriteAsync())
                {
                    destination.SetLength(0);
                    await destination.WriteAsync(data);
                }
                status.Text = picture ? "已保存截图。" : "已保存反馈文字。";
            }
            catch (Exception error) when (error is IOException or COMException or InvalidOperationException or UnauthorizedAccessException)
            { status.Text = "文件保存失败，请重新选择位置。"; }
            finally { saving = false; Refresh(); }
        }
        save.Click += async (_, _) => await Save(false);
        saveImage.Click += async (_, _) => await Save(true);
        dialog.Closing += (_, args) => { if (Busy()) args.Cancel = true; };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (draft is null)
            {
                var rows = runtime.IsChecked == true || mpv.IsChecked == true || device.IsChecked == true ? snapshot() : [];
                publicDescription.Text = SensitiveText.Hide(description.Text.Trim());
                draft = CreateReport((string)categories.SelectedItem, description.Text, rows,
                    runtime.IsChecked == true, mpv.IsChecked == true, device.IsChecked == true);
                text.Text = draft; fields.Visibility = Visibility.Collapsed;
                preview.Visibility = previewActions.Visibility = Visibility.Visible;
                saveImage.Visibility = screenshot is null ? Visibility.Collapsed : Visibility.Visible;
                dialog.Title = "预览反馈"; status.Text = "";
                dialog.PrimaryButtonText = canUpload ? "提交并公开描述" : "";
                Refresh();
                scroll.ChangeView(null, 0, null, true);
                return;
            }
            if (Busy() || sent || !canUpload) return;
            var hold = args.GetDeferral();
            sending = true; edit.IsEnabled = false; Refresh();
            id ??= Guid.NewGuid().ToString("N");
            status.Text = "正在上传…";
            try
            {
                await YingyuServices.Submit(id, draft, publicDescription.Text, screenshot, CancellationToken.None);
                sent = true; dialog.PrimaryButtonText = "已上传"; status.Text = $"反馈已收件，描述将发布到 GitHub。反馈编号 {id}";
            }
            catch (InvalidOperationException error) { status.Text = error.Message; }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException
                or System.Text.Json.JsonException or KeyNotFoundException)
            { status.Text = "反馈连接未完成，可重试或复制。"; }
            finally { sending = false; edit.IsEnabled = !sent; Refresh(); hold.Complete(); }
        };
        return dialog;
    }

    internal static string CreateReport(string category, string description, IReadOnlyList<LogRow> rows,
        bool runtime, bool mpv, bool device)
    {
        var report = new StringBuilder($"映屿 Windows 问题反馈 · {WindowsReleaseCheck.InstalledVersion}\n")
            .AppendLine($"问题类型：{category}").AppendLine(SensitiveText.Hide(description.Trim()));
        bool Playback(LogRow row) => row.Place.Contains("播放", StringComparison.Ordinal)
            || row.Kind.Contains("播放", StringComparison.Ordinal) || row.Place.Contains("mpv", StringComparison.OrdinalIgnoreCase);
        void Add(string heading, IEnumerable<LogRow> selected, int count)
        {
            report.AppendLine(heading);
            foreach (var row in selected.Take(count))
            {
                var line = SensitiveText.Hide($"{row.FullTime} {row.Place} {row.Level} {row.Kind} {row.Result}");
                report.AppendLine(line[..Math.Min(line.Length, 250)]);
            }
        }
        if (runtime) Add("最近软件运行日志", rows.Reverse().Where(row => !Playback(row)), 20);
        if (mpv) Add("最近播放诊断", rows.Reverse().Where(Playback), 30);
        if (device)
        {
            report.AppendLine($"系统：Windows {Environment.OSVersion.Version} · {RuntimeInformation.ProcessArchitecture}");
            Add("最近解码信息", rows.Reverse().Where(row => row.Result.Contains("hwdec=", StringComparison.Ordinal)), 4);
        }
        return report.ToString();
    }

    static async Task<InMemoryRandomAccessStream> EncodeScreenshot(IRandomAccessStream source)
    {
        if (source.Size > 24 * 1024 * 1024) throw new IOException();
        var decoder = await BitmapDecoder.CreateAsync(source);
        if ((long)decoder.PixelWidth * decoder.PixelHeight > 64_000_000) throw new IOException();
        var transform = new BitmapTransform();
        uint edge = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
        if (edge > 1600)
        {
            transform.ScaledWidth = Math.Max(1, decoder.PixelWidth * 1600 / edge);
            transform.ScaledHeight = Math.Max(1, decoder.PixelHeight * 1600 / edge);
        }
        using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var stream = new InMemoryRandomAccessStream();
        try
        {
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();
            if (stream.Size > 1024 * 1024) throw new IOException();
            stream.Seek(0);
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
