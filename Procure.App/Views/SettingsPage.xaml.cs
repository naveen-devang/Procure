using System;
using System.ComponentModel;
using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Extensions.DependencyInjection;
using Windows.UI;
using Procure.Models;
using Procure.PageModels;

namespace Procure.App.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPageModel Vm { get; }
    private bool _syncing;
    private bool _loaded;

    private record Section(string Key, string Label);

    private static readonly Section[] Sections =
    {
        new("Appearance", "Appearance"),
        new("Navigation", "Navigation & Sidebar"),
        new("Procurement", "Procurement Defaults"),
        new("Currency", "Currency & Rates"),
        new("Columns", "Custom Columns"),
        new("Updates", "Updates"),
        new("Storage", "Storage & Data"),
        new("Shortcuts", "Keyboard Shortcuts"),
    };

    public SettingsPage()
    {
        InitializeComponent();
        Vm = App.Services.GetRequiredService<SettingsPageModel>();
        DataContext = Vm;

        Rail.ItemsSource = Sections;
        Vm.PropertyChanged += OnVmPropertyChanged;
        Loaded += OnLoaded;
        Procure.App.Platform.LegacyInstallCleanup.Changed += OnOldCopyChanged;
        Unloaded += (_, _) => Procure.App.Platform.LegacyInstallCleanup.Changed -= OnOldCopyChanged;
        // SelectedThemeMode changes BEFORE the new theme is applied, so that repaint used the old
        // theme's accent shade. Paint again once the page has actually changed theme.
        ActualThemeChanged += (_, _) => PaintModeChips();
        Unloaded += (_, _) => Vm.PropertyChanged -= OnVmPropertyChanged;
    }

    private void OnOldCopyChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(ShowOldCopyNotice);

    private void ShowOldCopyNotice()
    {
        var failure = Procure.App.Platform.LegacyInstallCleanup.LastFailure;
        OldCopyNotice.IsOpen = failure is not null;
        OldCopyNotice.Message = failure is null ? "" : $"Your data is safe. Reason: {failure}.";
    }

    private async void RetryOldCopyRemoval_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b) b.IsEnabled = false;
        await Procure.App.Platform.LegacyInstallCleanup.RunIfDueAsync();
        if (sender is Button again) again.IsEnabled = true;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        SyncFromVm();
        ShowOldCopyNotice();
        if (_loaded) return;
        _loaded = true;
        try
        {
            await App.Services.GetRequiredService<Procure.Data.SqliteDatabase>().InitializeAsync();
        }
        catch (Exception ex)
        {
            Procure.Utilities.CrashLog.Write("SettingsPage load failed", ex);
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(Vm.SelectedSection) or nameof(Vm.SelectedThemeMode) or nameof(Vm.SelectedAccentTheme))
            SyncFromVm();
    }

    private void SyncFromVm()
    {
        _syncing = true;
        Rail.SelectedItem = Sections.FirstOrDefault(s => s.Key == Vm.SelectedSection) ?? Sections[0];
        PaintModeChips();
        foreach (var a in Vm.AvailableAccentThemes) a.IsSelected = a.Id == Vm.SelectedAccentTheme;
        _syncing = false;
    }

    /// <summary>Repaints the three Color Mode pills. Runs on every theme *and* accent change, so
    /// the lit pill always carries the live accent - a plain binding would go stale on an accent
    /// switch, and a Checked visual state goes stale on a light/dark switch.</summary>
    private static readonly SolidColorBrush Transparent = new(Microsoft.UI.Colors.Transparent);

    private void PaintModeChips()
    {
        var accent = (SolidColorBrush)Application.Current.Resources["PrimaryTextBrush"];
        var c = accent.Color;
        // Contrast picked from the accent itself, not from a theme brush: the theme dictionaries
        // resolve against the app's theme, which is not yet the one this page is switching to.
        var luma = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        var onAccent = new SolidColorBrush(luma > 0.6 ? Color.FromArgb(255, 20, 20, 20) : Microsoft.UI.Colors.White);

        void Paint(Border fill, TextBlock text, bool on)
        {
            // Both states painted from code with live brushes. The off state used to fall back to a
            // {ThemeResource} set in XAML, and a theme switch re-applies those over code-set values,
            // so the highlight stayed on the old pill after switching Dark -> Light.
            fill.Background = on ? accent : Transparent;
            text.Foreground = on ? onAccent : Procure.App.Converters.BoardTheme.Themed("AppTextPrimary");
        }

        Paint(DarkFill, DarkText, Vm.SelectedThemeMode is "Dark" or "");
        Paint(LightFill, LightText, Vm.SelectedThemeMode == "Light");
        Paint(SystemFill, SystemText, Vm.SelectedThemeMode == "System");
    }

    private void Rail_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || Rail.SelectedItem is not Section s) return;
        Vm.SelectSectionCommand.Execute(s.Key);
    }

    private void ThemeMode_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not FrameworkElement { Tag: string mode }) return;
        Vm.SelectThemeModeCommand.Execute(mode);   // SyncFromVm re-checks the right one
    }

    private void Swatch_Click(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not FrameworkElement { Tag: string id }) return;
        Vm.SelectAccentThemeCommand.Execute(id);   // SyncFromVm flips IsSelected on the list
    }

    private void StageUp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s }) Vm.MoveDefaultStageUpCommand.Execute(s);
    }

    private void StageDown_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s }) Vm.MoveDefaultStageDownCommand.Execute(s);
    }

    private void StageRemove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string s }) Vm.RemoveDefaultStageCommand.Execute(s);
    }

    private void DeleteColumn_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CustomColumnDefinition def)
            Vm.ColumnsModel.DeleteColumnCommand.Execute(def);
    }

    private void DeleteCurrencyRate_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is CurrencyRateRow row)
            Vm.RemoveCurrencyRateCommand.Execute(row);
    }

    // The update is downloaded: install it. The app closes the normal way and the installer shows its own
    // progress; on a failure the main window says why.
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (App.Services.GetRequiredService<Procure.App.Platform.ShellContext>().Window is not MainWindow main) return;
        var button = sender as Button;
        if (button is not null) { button.IsEnabled = false; button.Content = "Installing..."; }
        if (await main.InstallUpdateNowAsync()) return;
        if (button is not null) { button.IsEnabled = true; button.Content = "Install and restart"; }
    }
}
