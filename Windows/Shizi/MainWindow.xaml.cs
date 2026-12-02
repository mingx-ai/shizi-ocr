using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using OcrLanguage = Windows.Globalization.Language;

namespace Shizi;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer copyFeedback = new() { Interval = TimeSpan.FromSeconds(2) };
    private GlobalHotkey? hotkey;
    private BitmapSource? currentImage;
    private bool busy;
    private bool closed;
    private bool refreshingLanguages;
    private bool returningFromSettings;

    public MainWindow()
    {
        InitializeComponent();
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Open,
            async (_, _) => await RunAsync(ImportAsync), (_, e) => e.CanExecute = !busy && !closed));
        copyFeedback.Tick += (_, _) => UpdateCopyLabel();
        RefreshLanguages();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        hotkey = GlobalHotkey.TryRegister(this, StartCaptureFromHotkey);
        ShortcutHint.Text = hotkey is null
            ? "全局快捷键不可用，可点击截屏"
            : "全局截屏  Ctrl + Shift + 2";
    }

    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        copyFeedback.Stop();
        hotkey?.Dispose();
        base.OnClosed(e);
    }

    protected override async void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (busy || closed || !IsInitialized ||
            (!returningFromSettings && LanguagePicker.SelectedItem is not null))
            return;

        returningFromSettings = false;
        bool changed = RefreshLanguages();
        if (changed && currentImage is not null)
            await RunAsync(RecognizeCurrentAsync);
    }

    private bool RefreshLanguages()
    {
        string? lastTag = (LanguagePicker.SelectedItem as OcrLanguage)?.LanguageTag;
        IReadOnlyList<OcrLanguage> languages;
        try
        {
            languages = TextRecognition.Languages();
        }
        catch (Exception ex)
        {
            ShowNotice("无法读取 Windows 识别语言。" + ex.Message);
            return false;
        }

        var culture = CultureInfo.CurrentUICulture;
        var selected = languages.FirstOrDefault(lang => SameTag(lang.LanguageTag, lastTag))
            ?? languages.FirstOrDefault(lang => SameTag(lang.LanguageTag, culture.Name))
            ?? languages.FirstOrDefault(lang => lang.LanguageTag.Split('-')[0].Equals(
                culture.TwoLetterISOLanguageName, StringComparison.OrdinalIgnoreCase))
            ?? languages.FirstOrDefault();
        refreshingLanguages = true;
        try
        {
            LanguagePicker.ItemsSource = languages;
            LanguagePicker.SelectedItem = selected;
            LanguagePicker.IsEnabled = !busy && selected is not null;
        }
        finally
        {
            refreshingLanguages = false;
        }

        if (selected is null)
            ShowMissingLanguage();
        else
            Notice.Visibility = Visibility.Collapsed;
        return !SameTag(lastTag, selected?.LanguageTag);
    }

    private static bool SameTag(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!refreshingLanguages && LanguagePicker.SelectedItem is not null && currentImage is not null)
            await RunAsync(RecognizeCurrentAsync);
    }

    private void ShowNotice(string message)
    {
        NoticeText.Text = message;
        Notice.Visibility = Visibility.Visible;
    }

    private void ShowMissingLanguage() =>
        ShowNotice("点击下方「语言设置」，添加所需语言并安装其光学字符识别（OCR）组件。");

    private void OpenSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            returningFromSettings = true;
            Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            returningFromSettings = false;
            ShowNotice("无法打开语言设置。请从「设置」进入「时间和语言」。" + ex.Message);
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy || closed) return;
        SetBusy(true);
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            if (!closed) ShowNotice(ex.Message);
        }
        finally
        {
            if (!closed) SetBusy(false);
        }
    }

    private void SetBusy(bool value)
    {
        busy = value;
        HomeActions.IsEnabled = ResultActions.IsEnabled = RetryButton.IsEnabled = !value;
        LanguagePicker.IsEnabled = !value && LanguagePicker.SelectedItem is not null;
        SettingsButton.IsEnabled = !value;
        BusyIndicator.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void StartCaptureFromHotkey() => await RunAsync(CaptureAsync);
    private async void StartCapture(object sender, RoutedEventArgs e) => await RunAsync(CaptureAsync);

    private async Task CaptureAsync()
    {
        WindowState originalState = WindowState;
        bool wasActive = IsActive;
        BitmapSource? captured = null;
        bool failed = false;
        Hide();
        try
        {
            await System.Windows.Threading.Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            captured = await ScreenPicker.PickAsync();
        }
        catch (Exception ex)
        {
            failed = true;
            throw new InvalidOperationException("未能截取屏幕。" + ex.Message, ex);
        }
        finally
        {
            if (!closed)
            {
                bool showResult = failed || captured is not null;
                ShowActivated = showResult || wasActive;
                if (showResult && originalState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Show();
                if (ShowActivated && WindowState != WindowState.Minimized) Activate();
                ShowActivated = true;
            }
        }
        if (!closed && captured is not null) await OpenImageAsync(captured, "屏幕截图");
    }

    private async void StartImport(object sender, RoutedEventArgs e) => await RunAsync(ImportAsync);

    private async Task ImportAsync()
    {
        var picker = new OpenFileDialog
        {
            Title = "导入图片",
            Filter = "图像文件|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff;*.gif|所有文件|*.*",
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;
        string path = picker.FileName;
        BitmapSource image = await Task.Run(() => TextRecognition.LoadImage(path));
        if (!closed) await OpenImageAsync(image, Path.GetFileName(path));
    }

    private async Task OpenImageAsync(BitmapSource image, string source)
    {
        currentImage = image;
        PreviewImage.Source = image;
        SourceName.Text = source;
        HomePanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;
        await RecognizeCurrentAsync();
    }

    private async void RetryRecognition(object sender, RoutedEventArgs e) => await RunAsync(RecognizeCurrentAsync);

    private async Task RecognizeCurrentAsync()
    {
        if (currentImage is null) return;
        ResultText.Clear();
        UpdateCopyLabel();
        if (LanguagePicker.SelectedItem is not OcrLanguage language)
        {
            ShowMissingLanguage();
            ShowResultStatus("需要识别语言", "安装语言组件后，回到拾字即可识别这张图片。");
            return;
        }

        Notice.Visibility = Visibility.Collapsed;
        ShowResultStatus("正在识别文字", "正在读取图像中的文字…");
        string text;
        try
        {
            text = await TextRecognition.RecognizeAsync(currentImage, language);
        }
        catch (Exception ex)
        {
            if (!closed) ShowResultStatus("识别失败", ex.Message, retry: true);
            return;
        }

        if (closed) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowResultStatus("未识别到文字", "可切换识别语言，或框选更清晰的文字区域。");
            return;
        }
        ResultText.Text = text;
        ResultText.Select(0, 0);
        ResultText.ScrollToHome();
        ResultStatus.Visibility = Visibility.Collapsed;
        ResultText.Visibility = Visibility.Visible;
        CopyButton.Visibility = Visibility.Visible;
        ResultText.Focus();
    }

    private void ShowResultStatus(string title, string detail, bool retry = false)
    {
        CopyButton.Visibility = ResultText.Visibility = Visibility.Collapsed;
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
        ResultStatus.Visibility = Visibility.Visible;
    }

    private void UpdateCopyLabel()
    {
        copyFeedback.Stop();
        CopyButton.Content = ResultText.SelectionLength == 0 ? "复制全文" : "复制选中";
    }

    private void OnTextSelectionChanged(object sender, RoutedEventArgs e) => UpdateCopyLabel();

    private void CanCopySelection(object sender, CanExecuteRoutedEventArgs e)
    {
        e.CanExecute = sender is TextBox textBox && textBox.SelectionLength > 0;
        e.Handled = true;
    }

    private void CopySelection(object sender, ExecutedRoutedEventArgs e)
    {
        CopyText(ResultText.SelectedText);
        e.Handled = true;
    }

    private void CopyResult(object sender, RoutedEventArgs e) =>
        CopyText(ResultText.SelectionLength == 0 ? ResultText.Text : ResultText.SelectedText);

    private void CopyText(string text)
    {
        if (text.Length == 0) return;
        try
        {
            Clipboard.SetText(text);
            CopyButton.Content = "已复制";
            Notice.Visibility = Visibility.Collapsed;
        }
        catch (ExternalException)
        {
            CopyButton.Content = "复制失败";
            ShowNotice("无法写入剪贴板。请稍后再试。");
        }
        copyFeedback.Stop();
        copyFeedback.Start();
    }
}
