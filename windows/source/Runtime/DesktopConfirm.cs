using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Yingyu.Update;

internal static class DesktopConfirm
{
    internal static async Task<bool> AskAsync(
        FrameworkElement anchor,
        string title,
        string message,
        string confirmText = "确认",
        string cancelText = "取消")
    {
        if (anchor.XamlRoot is not { } xamlRoot) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = xamlRoot,
            Title = title,
            Content = message,
            PrimaryButtonText = confirmText,
            CloseButtonText = cancelText,
            DefaultButton = ContentDialogButton.Close,
        };
        return await ModalProtection.Show(dialog) == ContentDialogResult.Primary;
    }
}
