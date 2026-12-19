using System;
using Microsoft.UI.Xaml.Controls;
using Procure.Services;
using Procure.Utilities;

namespace Procure.App.Platform;

// The WinUI error dialog. The other former placeholders (updates / CSV / PCR export /
// keyboard shortcuts) are now real ports - see UpdateService, PcrExportService,
// WinUiKeyboardShortcutService, and Procure.Core/Services/CsvExportService.

public sealed class WinUiErrorHandler : IErrorHandler
{
    private readonly ShellContext _shell;
    public WinUiErrorHandler(ShellContext shell) => _shell = shell;

    private bool _dialogOpen;

    public void HandleError(Exception ex)
    {
        CrashLog.Write("WinUiErrorHandler.HandleError", ex);
        if (_shell.XamlRoot is null) return;

        async void Show()
        {
            if (_dialogOpen) return;             // one error at a time; a burst of the same failure shows once
            _dialogOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = "Something went wrong",
                    Content = UserFacingError.Describe(ex),
                    CloseButtonText = "OK",
                    XamlRoot = _shell.XamlRoot,
                    RequestedTheme = (_shell.Window?.Content as Microsoft.UI.Xaml.FrameworkElement)?.RequestedTheme
                                     ?? Microsoft.UI.Xaml.ElementTheme.Default,
                };
                // Waits for any other open dialog: a second ShowAsync while one is open throws, and this
                // ran from inside callers' catch blocks, so that throw took the whole app down.
                await WinUiDialogService.ShowOneAtATimeAsync(dialog);
            }
            catch (Exception showEx)
            {
                CrashLog.Write("WinUiErrorHandler: could not show the error", showEx);
            }
            finally { _dialogOpen = false; }
        }

        var q = App.UiQueue;
        if (q.HasThreadAccess) Show(); else q.TryEnqueue(Show);
    }
}
