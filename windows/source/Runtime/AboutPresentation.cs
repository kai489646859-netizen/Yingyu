using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Yingyu.Update;

internal static class AboutPresentation
{
    internal static StackPanel CreateBetaCard(WindowsUpdatePublication.Beta beta, Action<WindowsUpdatePublication.Beta>? onInstallInApp = null)
    {
        var card = new StackPanel { Spacing = 8 };
        string header = beta.Installer is { } asset
            ? $"Windows 测试版 {beta.Version} · {asset.Length / (1024d * 1024):0.#} MiB"
            : $"Windows 测试版 {beta.Version}";
        card.Children.Add(new TextBlock
        {
            Text = header, FontSize = 16, TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        if (beta.Announcement.Length > 0)
            card.Children.Add(new TextBlock { Text = beta.Announcement, TextWrapping = TextWrapping.Wrap });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (beta.Installer is not null && onInstallInApp is not null)
        {
            var installBtn = new Button { Content = "软件内更新测试版" };
            installBtn.Click += (_, _) => onInstallInApp(beta);
            row.Children.Add(installBtn);
        }
        var link = new HyperlinkButton { Content = beta.Installer is not null ? "查看发布页" : "前往发布页下载 Beta", NavigateUri = beta.Page };
        if (DesktopTheme.Options.CinemaMode)
            link.Loaded += (_, _) => link.Foreground = DesktopVisuals.Brush(ReferenceSurfaces.Palette(link).Text);
        row.Children.Add(link);
        card.Children.Add(row);
        return card;
    }

    sealed class State
    {
        internal readonly StackPanel Body=new(){Spacing=20};
        internal readonly TextBlock Version=new(){FontSize=14};
        internal readonly TextBlock PathText=new(){FontSize=13,TextWrapping=TextWrapping.Wrap};
        internal readonly Border Card=new(){CornerRadius=new(14),Padding=new(24),BorderThickness=new(1)};
        internal readonly Border UpdateCard=new(){CornerRadius=new(14),Padding=new(24),BorderThickness=new(1)};
        internal readonly Action<WindowsReleaseCheck.Release> Offer;
        internal State(FrameworkElement page){
            var header=new StackPanel{Orientation=Orientation.Horizontal,Spacing=18};
            header.Children.Add(new Image{Width=56,Height=56,Source=new BitmapImage(new Uri(System.IO.Path.Combine(AppContext.BaseDirectory,"Assets","AppIconSource.png")))});
            var title=new StackPanel{Spacing=5};title.Children.Add(new TextBlock{Text="映屿",FontSize=28,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});title.Children.Add(Version);header.Children.Add(title);Body.Children.Add(header);
            var content=new StackPanel{Spacing=12};
            content.Children.Add(new TextBlock{Text="你的私人影院",FontSize=20,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold});
            content.Children.Add(new TextBlock{Text="连接 Emby 媒体库，整理片单，继续观看。",FontSize=15,TextWrapping=TextWrapping.Wrap});
            content.Children.Add(new TextBlock{Text="个人数据",FontSize=15,FontWeight=Microsoft.UI.Text.FontWeights.SemiBold,Margin=new(0,8,0,0)});
            content.Children.Add(new TextBlock{Text="账号、设置与观看记录保存在本机，覆盖更新时保留。海报优先读取已有缓存。",FontSize=14,TextWrapping=TextWrapping.Wrap});
            content.Children.Add(PathText);
            var feedback = new Button { Content = "问题反馈" };
            feedback.Click += async (_, _) =>
            {
                if (feedback.XamlRoot is not { } root || !feedback.IsEnabled) return;
                feedback.IsEnabled = false;
                try { await LogCenterLauncher.ShowFeedback(page, root); }
                finally { feedback.IsEnabled = true; }
            };
            content.Children.Add(feedback);
            content.Children.Add(new HyperlinkButton
            {
                Name = "GitHubRepositoryLink",
                Content = "GitHub 仓库",
                NavigateUri = new Uri("https://github.com/" + WindowsReleaseCheck.Repository),
                HorizontalAlignment = HorizontalAlignment.Left
            });
            Card.Child=content;Body.Children.Add(Card);
            var update = new Button { Content = "检查更新" };
            var releaseLink = new HyperlinkButton { Content = "查看发布说明和安装包", Visibility = Visibility.Collapsed };
            var updateStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 13 };
            var updateTitle = new TextBlock { Text = "软件更新", FontSize = 20 };
            var installed = new TextBlock { Text = $"当前版本 {WindowsUpdatePublication.DisplayVersion(WindowsReleaseCheck.InstalledVersion)}", FontSize = 13 };
            var notes = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var betaContent = new ContentControl
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Visibility = Visibility.Collapsed
            };
            var source = new ComboBox { Header = "优先下载源", SelectedIndex = -1 };
            source.Items.Add(YingyuServices.MirrorDisplayName); source.Items.Add("GitHub 官方源"); source.SelectedIndex = 0;
            var sourceStatus = new TextBlock { Text = YingyuServices.MirrorAvailable ? "默认优先 CNB 加速，失败自动回退 GitHub 官方源" : "下载源 · GitHub 官方源" };
            var download = new Button { Content = "下载安装包", Visibility = Visibility.Collapsed };
            var later = new Button { Content = "稍后更新", Visibility = Visibility.Collapsed };
            var pause = new Button { Content = "暂停下载", Visibility = Visibility.Collapsed };
            var install = new Button { Content = "安装更新", Visibility = Visibility.Collapsed };
            var progressBar = new ProgressBar { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actions.Children.Add(update); actions.Children.Add(later); actions.Children.Add(download); actions.Children.Add(pause); actions.Children.Add(install);
            WindowsReleaseCheck.Release? release = null;
            CancellationTokenSource? transfer = null;
            void ShowRelease(WindowsReleaseCheck.Release found)
            {
                release = found;
                string displayVer = WindowsUpdatePublication.DisplayVersion(found.Label);
                updateStatus.Text = found.Installer is null
                    ? $"发现 Windows {found.Label}。该发布缺少可校验的安装包资料，请查看发布页。"
                    : $"发现 Windows {found.Label} · {found.Installer.Length / (1024d * 1024):0.#} MiB";
                updateTitle.Text = found.DisplayVersionName is not null
                    ? $"发现新测试版 {displayVer}"
                    : $"发现新版本 {displayVer}";
                notes.Text = found.Announcement;
                sourceStatus.Text = found.IsMirror
                    ? $"下载源 · {YingyuServices.MirrorDisplayName}（失败自动回退 GitHub）"
                    : "下载源 · GitHub 官方源（支持自动容灾）";
                later.Visibility = Visibility.Visible;
                download.Content = "立即更新";
                download.Visibility = found.Installer is null ? Visibility.Collapsed : Visibility.Visible;
                install.Visibility = progressBar.Visibility = Visibility.Collapsed;
                releaseLink.NavigateUri = found.Page;
                releaseLink.Visibility = found.IsMirror ? Visibility.Collapsed : Visibility.Visible;
            }
            Offer = found =>
            {
                if (update.IsEnabled && (release is null || found.Version > release.Version)) ShowRelease(found);
            };
            later.Click += (_, _) =>
            {
                updateTitle.Text = "软件更新";
                release = null;
                notes.Text = updateStatus.Text = "";
                later.Visibility = download.Visibility = install.Visibility = releaseLink.Visibility = progressBar.Visibility = Visibility.Collapsed;
            };
            update.Click += async (_, _) =>
            {
                update.IsEnabled = false;
                later.Visibility = Visibility.Collapsed;
                release = null;
                notes.Text = ""; updateTitle.Text = "软件更新";
                betaContent.Content = null;
                betaContent.Visibility = Visibility.Collapsed;
                download.Visibility = install.Visibility = progressBar.Visibility = Visibility.Collapsed;
                releaseLink.Visibility = Visibility.Collapsed;
                updateStatus.Text = "正在检查 Windows 更新…";
                try
                {
                    WindowsUpdatePublication.Beta? beta = null;
                    var found = await WindowsReleaseCheck.Check(source.SelectedIndex == 1, value => beta = value);
                    if (beta is not null)
                    {
                        betaContent.Content = CreateBetaCard(beta, selectedBeta =>
                        {
                            if (selectedBeta.Installer is null || transfer is not null) return;
                            var betaRelease = new WindowsReleaseCheck.Release(
                                System.Version.Parse(WindowsUpdatePublication.StableBase(selectedBeta.Version)),
                                selectedBeta.Page,
                                selectedBeta.Installer,
                                selectedBeta.Announcement,
                                IsMirror: YingyuServices.OwnAsset(selectedBeta.Installer.Address),
                                DisplayVersionName: selectedBeta.Version);
                            betaContent.Visibility = Visibility.Collapsed;
                            ShowRelease(betaRelease);
                            _ = StartDownloadAsync();
                        });
                        betaContent.Visibility = Visibility.Visible;
                    }
                    if (found is null)
                    {
                        updateStatus.Text = beta is not null
                            ? "暂无更高正式版，下方已检测到新测试版。"
                            : "当前已是最新版本（已同时检查正式版与测试版）。";
                        return;
                    }
                    ShowRelease(found);
                }
                catch (Exception error) when (error is InvalidOperationException or HttpRequestException or OperationCanceledException
                    or System.Text.Json.JsonException or FormatException or System.Security.Cryptography.CryptographicException or KeyNotFoundException)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=check; reason={WindowsReleaseCheck.FailureCode(error)}");
                    updateStatus.Text = error is InvalidOperationException ? error.Message : "暂时无法查询 Windows 更新，请重试或查看发布页。";
                    releaseLink.NavigateUri = new Uri(WindowsGitHubReleasePage.Releases);
                    releaseLink.Visibility = Visibility.Visible;
                }
                catch (Exception error)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=check; reason=unexpected; type={error.GetType().Name}");
                    updateStatus.Text = "检查更新时发生异常，请重试或查看发布页。";
                    releaseLink.NavigateUri = new Uri(WindowsGitHubReleasePage.Releases);
                    releaseLink.Visibility = Visibility.Visible;
                }
                finally { update.IsEnabled = true; }
            };
            pause.Click += (_, _) => { pause.IsEnabled = false; transfer?.Cancel(); };
            async Task StartDownloadAsync()
            {
                if (release?.Installer is not {} asset || transfer is not null) return;
                using var request = new CancellationTokenSource();
                transfer = request;
                update.IsEnabled = false;
                later.Visibility = Visibility.Collapsed;
                download.Visibility = install.Visibility = Visibility.Collapsed;
                pause.Visibility = progressBar.Visibility = Visibility.Visible;
                pause.IsEnabled = true;
                progressBar.Value = 0;
                updateStatus.Text = "正在准备下载…";
                var progress = new Progress<WindowsUpdateDownload.ProgressSnapshot>(snapshot =>
                {
                    if (!ReferenceEquals(transfer, request) || request.IsCancellationRequested) return;
                    progressBar.Value = snapshot.Bytes * 100d / asset.Length;
                    sourceStatus.Text = $"当前下载源 · {snapshot.SourceLabel}（失败自动回退）";
                    if (snapshot.Notice is { Length: > 0 } notice)
                    {
                        updateStatus.Text = notice;
                        return;
                    }
                    string speedText = snapshot.BytesPerSecond >= 1024 * 1024
                        ? $" · {snapshot.BytesPerSecond / (1024d * 1024):0.0} MiB/s"
                        : snapshot.BytesPerSecond > 0
                            ? $" · {snapshot.BytesPerSecond / 1024d:0} KiB/s"
                            : "";
                    updateStatus.Text = snapshot.Bytes == asset.Length ? "正在校验 SHA-256…"
                        : $"已下载 {snapshot.Bytes / (1024d * 1024):0.#} / {asset.Length / (1024d * 1024):0.#} MiB{speedText}";
                });
                try
                {
                    await WindowsUpdateDownload.Fetch(asset, progress, request.Token);
                    progressBar.Value = 100;
                    updateStatus.Text = "安装包已下载并通过 SHA-256 校验。";
                    install.Visibility = Visibility.Visible;
                }
                catch (OperationCanceledException) when (request.IsCancellationRequested)
                {
                    updateStatus.Text = "已暂停，继续下载时会尝试使用已下载部分。";
                    download.Content = "继续下载";
                    download.Visibility = Visibility.Visible;
                }
                catch (Exception error) when (error is IOException or HttpRequestException or OperationCanceledException or UnauthorizedAccessException)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=download; source={(release?.IsMirror == true ? "mirror" : "github")}; reason={WindowsReleaseCheck.FailureCode(error)}");
                    updateStatus.Text = error switch
                    {
                        HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError }
                            => "无法连接安装包下载服务器，请检查网络后重试。",
                        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                            => "安装包下载服务器的安全连接失败，请重试。",
                        UnauthorizedAccessException => "更新缓存无写入权限，检查安装目录权限后重试。",
                        OperationCanceledException => "安装包下载连接超时，请重试。",
                        IOException => error.Message,
                        _ => "下载安装包失败，请重试或查看发布页。"
                    };
                    releaseLink.NavigateUri = release is { IsMirror: false } ? release.Page : new Uri(WindowsGitHubReleasePage.Releases);
                    releaseLink.Visibility = Visibility.Visible;
                    download.Content = "重试下载";
                    download.Visibility = Visibility.Visible;
                }
                catch (Exception error)
                {
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=download; source={(release?.IsMirror == true ? "mirror" : "github")}; reason=unexpected; type={error.GetType().Name}");
                    updateStatus.Text = "下载安装包时发生异常，请重试或查看发布页。";
                    releaseLink.NavigateUri = release is { IsMirror: false } ? release.Page : new Uri(WindowsGitHubReleasePage.Releases);
                    releaseLink.Visibility = Visibility.Visible;
                    download.Content = "重试下载";
                    download.Visibility = Visibility.Visible;
                }
                finally { transfer = null; pause.Visibility = Visibility.Collapsed; update.IsEnabled = true;
                    if (release is not null) later.Visibility = Visibility.Visible; }
            }
            download.Click += async (_, _) => await StartDownloadAsync();
            install.Click += async (_, _) =>
            {
                if (release?.Installer is not {} asset || Body.XamlRoot is not {} root) return;
                update.IsEnabled = install.IsEnabled = false;
                try
                {
                    var dialog = new ContentDialog
                    {
                        XamlRoot = root, Title = $"安装 Windows {release.Label}",
                        Content = "安装程序会关闭映屿并覆盖更新。请先退出正在播放的影片，账号、进度与缓存保留在原目录。",
                        PrimaryButtonText = "打开安装程序", CloseButtonText = "稍后", DefaultButton = ContentDialogButton.Close
                    };
                    if (await ModalProtection.Show(dialog) != ContentDialogResult.Primary) return;
                    await WindowsUpdateDownload.Install(asset);
                    updateStatus.Text = "安装程序已启动，请完成覆盖安装。";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException)
                {
                    string reason = WindowsReleaseCheck.FailureCode(error);
                    PlaybackTransport.Write("Warning", "Windows.Update", $"stage=install; reason={reason}");
                    updateStatus.Text = error switch
                    {
                        System.ComponentModel.Win32Exception { NativeErrorCode: 1223 } => "已取消启动安装程序，可再次选择安装更新。",
                        System.ComponentModel.Win32Exception => $"Windows 未能启动已校验的安装包（{reason}）。可再次安装或查看发布页。",
                        UnauthorizedAccessException => "无法读取本机的更新缓存，请检查安装目录权限。",
                        IOException => error.Message,
                        _ => "无法启动安装程序，可再次安装或查看发布页。"
                    };
                    if (error is IOException)
                    {
                        download.Content = "重新下载";
                        download.Visibility = Visibility.Visible;
                        install.Visibility = Visibility.Collapsed;
                    }
                    releaseLink.NavigateUri = release is { IsMirror: false } ? release.Page : new Uri(WindowsGitHubReleasePage.Releases);
                    releaseLink.Visibility = Visibility.Visible;
                }
                finally { update.IsEnabled = install.IsEnabled = true; }
            };
            var updateContent = new StackPanel { Spacing = 10 };
            updateContent.Children.Add(updateTitle); updateContent.Children.Add(installed);
            updateContent.Children.Add(notes); updateContent.Children.Add(actions);
            updateContent.Children.Add(progressBar); updateContent.Children.Add(updateStatus);
            updateContent.Children.Add(sourceStatus); updateContent.Children.Add(releaseLink);
            if (YingyuServices.MirrorAvailable) updateContent.Children.Add(source);
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accent) && accent is Style style)
                download.Style = style;
            updateContent.Children.Add(betaContent);
            UpdateCard.Child = updateContent; Body.Children.Add(UpdateCard);
        }
    }
    static readonly ConditionalWeakTable<FrameworkElement,State> States=new();
    internal static void Offer(FrameworkElement page, WindowsReleaseCheck.Release release)
        => States.GetValue(page, p => new(p)).Offer(release);
    internal static void Apply(FrameworkElement page,DesktopThemePalette palette){
        if(Access.Get<object?>(page,"AboutSettingsSection") is not Border section)return;
        var state=States.GetValue(page,p=>new(p));
        if(!ReferenceEquals(section.Child,state.Body))section.Child=state.Body;
        section.MaxWidth=760;
        state.Version.Text="版本 "+typeof(AboutPresentation).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute),false).OfType<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+')[0];
        state.PathText.Text="数据目录："+CachePaths.UserDataRoot+"\n缓存目录："+CachePaths.CacheRoot;
        bool darkAbout = (palette.Background & 0xFFFFFF) < 0x808080;
        bool highContrast = DesktopLiquidGlass.IsHighContrast(palette);
        state.Card.CornerRadius = new(20);
        state.UpdateCard.CornerRadius = new(20);
        state.Card.Background = highContrast ? DesktopVisuals.Brush(palette.Surface) : DesktopVisuals.Brush(darkAbout ? 0xCC171F2Fu : 0xEBFFFFFFu);
        state.Card.BorderBrush = highContrast ? DesktopVisuals.Brush(palette.Text) : DesktopVisuals.Brush(darkAbout ? 0x22FFFFFFu : 0x1E0F172Au);
        state.UpdateCard.Background = highContrast ? DesktopVisuals.Brush(palette.Surface) : DesktopVisuals.Brush(darkAbout ? 0xCC171F2Fu : 0xEBFFFFFFu);
        state.UpdateCard.BorderBrush = highContrast ? DesktopVisuals.Brush(palette.Text) : DesktopVisuals.Brush(darkAbout ? 0x22FFFFFFu : 0x1E0F172Au);
        foreach(var btn in UiElements.Descendants(state.Body).OfType<Button>())
        {
            btn.CornerRadius = new(18);
            btn.MinHeight = Math.Max(btn.MinHeight, 38);
            btn.Padding = new Thickness(16, 8, 16, 8);
            btn.Foreground = DesktopVisuals.Brush(palette.Text);
            DesktopLiquidGlass.Apply(btn, palette, GlassButtonVariant.Neutral, darkAbout);
        }
        foreach(var text in UiElements.Descendants(state.Body).OfType<TextBlock>())text.Foreground=DesktopVisuals.Brush(text.FontSize>=15?palette.Text:palette.Secondary);
        // Settings' save footer does not describe the read-only About page.
        if(Access.Get<object?>(page,"SettingsView") is FrameworkElement settings)
            foreach(var text in UiElements.Descendants(settings).OfType<TextBlock>().Where(t=>t.Text=="设置会自动保存。"))text.Visibility=section.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible;
    }
}
