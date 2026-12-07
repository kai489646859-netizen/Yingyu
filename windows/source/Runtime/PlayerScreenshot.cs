using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Richasy.MpvKernel;
using Richasy.MpvKernel.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Yingyu.Update;

/// Saves a compatible SDR image after pending picture adjustments settle.
/// HDR output is captured from the scaled video renderer before sRGB export.
/// - Automatically copies the screenshot to the Windows clipboard for instant Ctrl+V.
/// - Displays a 3-second mini thumbnail preview card in the bottom-right corner.
internal static class PlayerScreenshot
{
    static readonly ConditionalWeakTable<object, State> Requests = new();
    static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    sealed class State
    {
        internal bool Saving;
        internal Border? PreviewCard;
        internal DispatcherQueueTimer? PreviewTimer;
    }

    internal static bool Available(object session)
        => !NativeDolby.IsClosing(session)
        && !Access.Get<bool>(session, "_startupTerminalFailure")
        && Access.Get<bool>(session, "_hasStartedPlayback")
        && Access.Get<MpvClient?>(session, "_mpvClient") is { IsDisposed: false }
        && (!Requests.TryGetValue(session, out var state) || !state.Saving);

    internal static Button CreateToolbarButton(object overlay)
    {
        var btn = new Button
        {
            Name = "DesktopScreenshotButton",
            Content = new FontIcon { Glyph = "\uE722", FontSize = 18 },
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24, 0, 0, 0),
            Padding = new Thickness(0),
            MinWidth = 44,
            MinHeight = 44,
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            Background = DesktopVisuals.Brush(0x9914181Eu),
            BorderBrush = DesktopVisuals.Brush(0x45FFFFFFu),
            BorderThickness = new Thickness(1),
            Foreground = DesktopVisuals.Brush(0xFFFFFFFFu),
        };
        btn.Resources["ButtonBackground"] = DesktopVisuals.Brush(0x9914181Eu);
        btn.Resources["ButtonBackgroundPointerOver"] = DesktopVisuals.Brush(0xCC242C3Au);
        btn.Resources["ButtonBackgroundPressed"] = DesktopVisuals.Brush(0xE62D3748u);
        btn.Resources["ButtonForeground"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonForegroundPointerOver"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonForegroundPressed"] = DesktopVisuals.Brush(0xFFFFFFFFu);
        btn.Resources["ButtonBorderBrush"] = DesktopVisuals.Brush(0x45FFFFFFu);
        btn.Resources["ButtonBorderBrushPointerOver"] = DesktopVisuals.Brush(0x78FFFFFFu);
        btn.Resources["ButtonBorderBrushPressed"] = DesktopVisuals.Brush(0x99FFFFFFu);
        Canvas.SetZIndex(btn, 55);
        ToolTipService.SetToolTip(btn, "截取当前画面并复制（S）");
        btn.Click += async (_, _) =>
        {
            try
            {
                if (PlayerFeedback.TryGetSession(overlay, out var session) && session != null)
                    await Save(session, Access.Get<int>(session, "_mediaGeneration"));
            }
            catch (Exception error)
            {
                PlaybackTransport.Write("Warning", "Playback.Screenshot", "截图按钮触发失败：" + error.GetType().Name);
            }
        };
        return btn;
    }

    internal static async Task Save(object session, int generation)
    {
        if (!Available(session) || generation != Access.Get<int>(session, "_mediaGeneration"))
            return;
        var client = Access.Get<MpvClient>(session, "_mpvClient");
        var overlay = Access.Get<object>(session, "_overlay");
        var state = Requests.GetOrCreateValue(session);
        state.Saving = true;
        string? staged = null;

        bool SameMedia() => !NativeDolby.IsClosing(session)
            && generation == Access.Get<int>(session, "_mediaGeneration")
            && ReferenceEquals(client, Access.Get<MpvClient?>(session, "_mpvClient"))
            && !client.IsDisposed;

        void Feedback(string text)
        {
            if (SameMedia()) Access.Call(overlay, "ShowActionFeedback", text, false);
        }

        try
        {
            await AndroidPlayerTools.WaitForPictureMenu(session, generation).WaitAsync(TimeSpan.FromSeconds(4));
            if (!SameMedia()) return;
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures,
                Environment.SpecialFolderOption.Create);
            if (string.IsNullOrWhiteSpace(pictures)) throw new IOException();
            string directory = Path.Combine(pictures, "Yingyu");
            string name = $"Yingyu-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}";
            var frame = Path.Combine(directory, "." + name + ".png");
            string finalPath = Path.Combine(directory, name + ".png");
            staged = frame;

            await Task.Run(() => PictureAdjustment.WithStableOutput(client, () =>
            {
                Directory.CreateDirectory(directory);
                if (!SameMedia()) return;

                string transfer = PlaybackTransport.Get(client, "video-target-params/gamma").Trim().ToLowerInvariant();
                bool confirmedSdr = transfer is "srgb" or "bt.1886" or "bt.709"
                    or "gamma1.8" or "gamma2.0" or "gamma2.2" or "gamma2.4" or "gamma2.6" or "gamma2.8";
                string prevTag = PlaybackTransport.Get(client, "options/screenshot-tag-colorspace");
                string prevHigh = PlaybackTransport.Get(client, "options/screenshot-high-bit-depth");
                if (prevTag is not ("yes" or "no") || prevHigh is not ("yes" or "no"))
                    throw new IOException("Screenshot options are unavailable.");
                try
                {
                    // MPV converts the renderer's capture to sRGB when tagging
                    // is disabled. Select PNG by extension and keep the current
                    // renderer's scaled HDR target until that conversion.
                    if (PlaybackTransport.Set(client, "screenshot-tag-colorspace", "no") < 0 ||
                        PlaybackTransport.Set(client, "screenshot-high-bit-depth", "no") < 0)
                        throw new IOException("Screenshot options were rejected.");

                    if (confirmedSdr && Capture("subtitles")) return;
                    if (!Capture("window")) throw new IOException("The current video frame could not be exported.");
                }
                finally
                {
                    PlaybackTransport.Set(client, "screenshot-tag-colorspace", prevTag);
                    PlaybackTransport.Set(client, "screenshot-high-bit-depth", prevHigh);
                }

                bool Capture(string mode)
                {
                    // A fallback must produce its own complete file.
                    if (File.Exists(frame)) File.Delete(frame);
                    return SameMedia() &&
                        (int)MpvNative.SetCommand(client.Handle, ["screenshot-to-file", frame, mode]) >= 0 &&
                        IsSdrPng(frame);
                }
            }));

            if (!SameMedia()) return;
            File.Move(frame, finalPath);
            staged = null;

            bool copied = await TryCopyToClipboardAsync(finalPath);
            string caption = copied ? "截图已保存并复制到剪贴板" : "截图已保存到图片 · Yingyu";
            ShowPreviewCard(overlay, state, finalPath, caption);
            Feedback(caption);
        }
        catch (Exception error)
        {
            PlaybackFeatureLog.Write(session, "video-screenshot", "save-failed", null, error.GetType().Name);
            Feedback(error is TimeoutException
                ? "画面调整仍在处理，请稍后截图"
                : "未能保存当前视频画面，请重试");
        }
        finally
        {
            state.Saving = false;
            if (staged is not null)
            {
                try { File.Delete(staged); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    static async Task<bool> TryCopyToClipboardAsync(string path)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var pkg = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            pkg.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
            pkg.SetStorageItems([file]);
            Clipboard.SetContent(pkg);
            Clipboard.Flush();
            return true;
        }
        catch { return false; }
    }

    static void ShowPreviewCard(object overlay, State state, string path, string caption)
    {
        try
        {
            if (Access.Get<Grid?>(overlay, "RootGrid") is not { } root) return;
            if (state.PreviewCard != null)
            {
                root.Children.Remove(state.PreviewCard);
                state.PreviewCard = null;
            }
            state.PreviewTimer?.Stop();

            var bitmap = new BitmapImage { DecodePixelWidth = 352 };
            using (var fileStream = File.OpenRead(path))
            {
                var mem = new MemoryStream();
                fileStream.CopyTo(mem);
                mem.Position = 0;
                bitmap.SetSource(mem.AsRandomAccessStream());
            }
            var img = new Image
            {
                Width = 176,
                Height = 99,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill,
                Source = bitmap,
            };
            var imgClip = new Border
            {
                CornerRadius = new CornerRadius(8),
                Child = img,
            };
            var label = new TextBlock
            {
                Text = caption,
                FontSize = 11.5,
                Foreground = DesktopVisuals.Brush(0xF2FFFFFFu),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            var card = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 24, 96),
                Padding = new Thickness(8),
                CornerRadius = new CornerRadius(12),
                Background = DesktopVisuals.Brush(0xE614181Eu),
                BorderBrush = DesktopVisuals.Brush(0x40FFFFFFu),
                BorderThickness = new Thickness(1),
                Child = new StackPanel
                {
                    Spacing = 6,
                    Children = { imgClip, label },
                },
            };
            Canvas.SetZIndex(card, 92);
            card.Tapped += (_, _) =>
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
                catch { }
            };
            root.Children.Add(card);
            state.PreviewCard = card;

            if (state.PreviewTimer is null)
            {
                var created = root.DispatcherQueue.CreateTimer();
                created.IsRepeating = false;
                created.Interval = TimeSpan.FromSeconds(3.2);
                created.Tick += (_, _) =>
                {
                    if (state.PreviewCard != null)
                    {
                        root.Children.Remove(state.PreviewCard);
                        state.PreviewCard = null;
                    }
                };
                state.PreviewTimer = created;
            }
            state.PreviewTimer.Stop();
            state.PreviewTimer.Start();
        }
        catch { }
    }

    static bool IsSdrPng(string path)
    {
        if (!File.Exists(path)) return false;
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[25];
        return stream.Length > 32
            && stream.ReadAtLeast(header, header.Length, false) == header.Length
            && header[..8].SequenceEqual(PngSignature)
            && header[12..16].SequenceEqual("IHDR"u8)
            && header[24] == 8;
    }
}
