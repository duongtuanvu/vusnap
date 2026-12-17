using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VuSnap.Services;

namespace VuSnap.Windows;

internal sealed class TextAnalysisWindow : Window
{
    private readonly Func<OcrOption, CancellationToken, Task<string>> _recognize;
    private readonly ComboBox _languages = new() { DisplayMemberPath = "Display", MinWidth = 0, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBox _text = new()
    {
        AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        VerticalContentAlignment = VerticalAlignment.Top, FontSize = 14, Padding = new Thickness(12),
    };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8), FontSize = 12 };
    private readonly Button _run = new() { Padding = new Thickness(16, 7, 16, 7), Height = 34, FontSize = 12.5 };
    private readonly Button _cancel = new() { Padding = new Thickness(12, 7, 12, 7), IsEnabled = false };
    private readonly Button _copy = new() { Padding = new Thickness(14, 7, 14, 7), Height = 34, FontSize = 12.5, IsEnabled = false };
    private CancellationTokenSource? _job;
    private bool _closed;

    public TextAnalysisWindow(BitmapSource image)
        : this((option, token) => OfflineOcrService.RecognizeAsync(image, option, token)) { }

    internal TextAnalysisWindow(Func<OcrOption, CancellationToken, Task<string>> recognize)
    {
        _recognize = recognize;
        Title = Loc.T("ocr.title"); Width = 720; Height = 530; MinWidth = 440; MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        SetResourceReference(BackgroundProperty, "WindowBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        ThemeManager.HookWindowChrome(this, () => ThemeManager.IsDark(SettingsService.Load().Theme));
        _run.Style = (Style)Application.Current.FindResource("GradientButton");
        _copy.Style = (Style)Application.Current.FindResource("GradientButton");

        var root = new DockPanel { Margin = new Thickness(20) };
        var top = new StackPanel();

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var privacyPill = new Border
        {
            CornerRadius = new CornerRadius(999), Padding = new Thickness(10, 3, 10, 3), BorderThickness = new Thickness(1),
            Child = new TextBlock { Text = Loc.T("ocr.privacy"), FontSize = 11, FontWeight = FontWeights.SemiBold },
        };
        privacyPill.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        privacyPill.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
        ((TextBlock)privacyPill.Child).SetResourceReference(TextBlock.ForegroundProperty, "AccentTextBrush");
        DockPanel.SetDock(privacyPill, Dock.Right);
        header.Children.Add(privacyPill);
        header.Children.Add(new TextBlock { Text = Loc.T("ocr.title"), FontSize = 17, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(header);

        var help = new TextBlock { Text = Loc.T("ocr.help"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 0, 0, 12) };
        help.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        top.Children.Add(help);

        top.Children.Add(new TextBlock { Text = Loc.T("ocr.language"), FontWeight = FontWeights.SemiBold, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 6) });
        var toolbar = new Grid();
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1,GridUnitType.Star) });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _run.Content = Loc.T("ocr.run"); _cancel.Content = Loc.T("utility.cancel");
        _cancel.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(_run,1); Grid.SetColumn(_cancel,2);
        toolbar.Children.Add(_languages); toolbar.Children.Add(_run); toolbar.Children.Add(_cancel);
        top.Children.Add(toolbar);
        _status.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        top.Children.Add(_status);
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _copy.Content = Loc.T("utility.copy");
        var close = new Button { Content = Loc.T("utility.close"), IsCancel = true, Padding = new Thickness(14, 7, 14, 7), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(_copy); buttons.Children.Add(close);
        DockPanel.SetDock(buttons, Dock.Bottom); root.Children.Add(buttons); root.Children.Add(_text); Content = root;

        _run.Click += async (_, _) => await RunAsync();
        _cancel.Click += (_, _) => _job?.Cancel();
        _copy.Click += async (_, _) => await CopyAsync();
        _text.TextChanged += (_, _) => _copy.IsEnabled = _job is null && _text.Text.Length > 0;
        Closed += (_, _) => { _closed = true; _job?.Cancel(); _text.Clear(); };
        Loaded += (_, _) =>
        {
            var options = OfflineOcrService.Options();
            _languages.ItemsSource = options;
            _languages.SelectedItem = options.FirstOrDefault(x => x.Language == "vie+eng")
                ?? options.FirstOrDefault(x => Loc.Lang == "vi" && (x.Language == "vie" || x.Language.StartsWith("vi-")))
                ?? options.FirstOrDefault(x => x.Language.StartsWith("en-") || x.Language == "eng") ?? options.FirstOrDefault();
            _run.IsEnabled = options.Count > 0;
            if (options.Count == 0) _status.Text = "[ERR_OCR_001] " + Loc.T("ocr.unavailable");
        };
    }

    private async Task RunAsync()
    {
        if (_closed || _job is not null || _languages.SelectedItem is not OcrOption option) return;
        using var job = new CancellationTokenSource();
        _job = job;
        _run.IsEnabled = _languages.IsEnabled = _copy.IsEnabled = false;
        _cancel.IsEnabled = true;
        // Leave the editor untouched while retrying, including the user's selection and undo history.
        _text.IsReadOnly = true;
        _status.Text = Loc.T("ocr.running");

        void KeepText(string message)
        {
            if (!_closed && _job == job)
                _status.Text = _text.Text.Length == 0 ? message : message + " " + Loc.T("ocr.kept");
        }

        try
        {
            var result = await _recognize(option, job.Token);
            if (_closed || _job != job) return;
            // Cancel can be clicked after the engine finishes but before the dispatcher resumes.
            job.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(result))
            {
                KeepText(Loc.T("ocr.empty"));
                return;
            }
            _text.Text = result;
            _status.Text = Loc.T("ocr.done");
        }
        catch (Exception ex) when (ex is OperationCanceledException || job.IsCancellationRequested)
        {
            KeepText(Loc.T("ocr.timeout"));
        }
        catch (Exception ex)
        {
            var code = ex is UtilityException ue ? ue.Code : "ERR_OCR_004";
            ErrorLog.Write(code, ex);
            KeepText("[" + code + "] " + Loc.T(code switch
            {
                "ERR_OCR_001" => "ocr.unavailable",
                "ERR_OCR_002" => "ocr.large",
                "ERR_OCR_003" => "ocr.timeout",
                _ => "ocr.failed"
            }));
        }
        finally
        {
            if (_job == job)
            {
                _job = null;
                if (!_closed)
                {
                    _run.IsEnabled = _languages.IsEnabled = true;
                    _cancel.IsEnabled = false;
                    _text.IsReadOnly = false;
                    _copy.IsEnabled = _text.Text.Length > 0;
                }
            }
        }
    }

    private async Task CopyAsync()
    {
        var value = _text.SelectionLength > 0 ? _text.SelectedText : _text.Text;
        if (value.Length == 0) return;
        try
        {
            for (int i = 0; ; i++)
            {
                try { Clipboard.SetText(value); break; }
                catch (COMException) when (i < 5) { await Task.Delay(60); }
            }
            if (!_closed) _status.Text = Loc.T("utility.copied");
        }
        catch (Exception ex) { ErrorLog.Write(ErrorCodes.Clipboard, ex); if (!_closed) _status.Text = "[" + ErrorCodes.Clipboard + "] " + Loc.T("err.copy"); }
    }
}
