using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Hisui.Pdf.App.Localization;
using Hisui.Pdf.App.Services;
using Hisui.Pdf.App.ViewModels;

namespace Hisui.Pdf.App.Views;

/// <summary>
/// Acquisition from a scanner: device, source, colour and resolution, a Scan button that adds pages to a preview strip
/// (again and again: sheet after sheet on the glass, stack after stack in the feeder), then what to make of the pages.
/// Stays open while scanning; closing it stops the scan before the next sheet.
/// </summary>
internal sealed class ScanDialog : Window
{
    private const double ThumbHeight = 150;

    private readonly IScannerService _scanner;
    private readonly ILocalizer _loc = Localizer.Instance;
    private readonly string? _preferredDevice;
    private readonly List<(ScannedPage Page, Bitmap? Thumb)> _pages = [];
    private IReadOnlyList<ScannerDevice> _devices = [];
    private CancellationTokenSource? _scan;
    private bool _listing;

    private readonly ComboBox _device = new() { Name = "ScanDevice", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _refresh = new() { Name = "ScanRefresh", Padding = new Thickness(12, 6) };
    private readonly ComboBox _source = new() { Name = "ScanSource", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _color = new() { Name = "ScanColor", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _dpi = new() { Name = "ScanDpi", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly Button _start = new() { Name = "ScanStart", Classes = { "primary" } };
    private readonly Button _stop = new() { Name = "ScanStop", Padding = new Thickness(12, 6), IsVisible = false };
    private readonly TextBlock _status = new() { Name = "ScanStatus", Classes = { "dialog-hint" }, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _strip = new() { Name = "ScanPages", Orientation = Orientation.Horizontal, Spacing = 10 };
    private readonly TextBlock _empty = new() { Classes = { "dialog-hint" }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _count = new() { Name = "ScanCount", Classes = { "caption" } };
    private readonly RadioButton _newDocument = new() { Name = "ScanNewDocument", GroupName = "scanDestination" };
    private readonly RadioButton _append = new() { Name = "ScanAppend", GroupName = "scanDestination" };
    private readonly CheckBox _ocr = new() { Name = "ScanOcr" };
    private readonly Button _ok = new() { Name = "ScanOk", Classes = { "primary" }, IsEnabled = false };
    private readonly Button _cancel = new() { Name = "ScanCancel", Padding = new Thickness(16, 6) };

    private ScanDialog(IScannerService scanner, ScanPrompt prompt)
    {
        _scanner = scanner;
        _preferredDevice = prompt.DeviceId;
        Title = _loc["Scan.Title"];
        Width = 720;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _refresh.Content = _loc["Scan.Refresh"];
        _start.Content = _loc["Scan.Start"];
        _stop.Content = _loc["Scan.Stop"];
        _empty.Text = _loc["Scan.NoPages"];
        _newDocument.Content = _loc["Scan.Destination.New"];
        _append.Content = _loc[prompt.CanAppend ? "Scan.Destination.Append" : "Scan.Destination.AppendNone"];
        _append.IsEnabled = prompt.CanAppend;
        _newDocument.IsChecked = true;
        _ocr.Content = _loc["Scan.Ocr"];
        _ok.Content = _loc["Scan.Ok"];
        _cancel.Content = _loc["Dialog.Cancel"];

        _source.ItemsSource = new[] { _loc["Scan.Source.Flatbed"], _loc["Scan.Source.Feeder"] };
        _source.SelectedIndex = prompt.Settings.Source == ScanSource.Feeder ? 1 : 0;
        _color.ItemsSource = new[] { _loc["Scan.Color.Color"], _loc["Scan.Color.Grayscale"], _loc["Scan.Color.BlackAndWhite"] };
        _color.SelectedIndex = (int)prompt.Settings.Color;
        _dpi.ItemsSource = ScanSettings.Resolutions.Select(r => _loc.Format("Scan.DpiValue", r)).ToList();
        _dpi.SelectedIndex = Math.Max(0, ScanSettings.Resolutions.ToList().IndexOf(prompt.Settings.Dpi));

        var deviceRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,8,Auto") };
        deviceRow.Children.Add(_device);
        Grid.SetColumn(_refresh, 2);
        deviceRow.Children.Add(_refresh);

        var options = new Grid { ColumnDefinitions = new ColumnDefinitions("*,12,*,12,*") };
        options.Children.Add(Captioned(_loc["Scan.Source"], _source, 0));
        options.Children.Add(Captioned(_loc["Scan.Color"], _color, 2));
        options.Children.Add(Captioned(_loc["Scan.Dpi"], _dpi, 4));

        var preview = new Border
        {
            Height = ThumbHeight + 62,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10),
            Child = new Panel
            {
                Children =
                {
                    _empty,
                    new ScrollViewer
                    {
                        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                        Content = _strip,
                    },
                },
            },
        };
        preview.Bind(Border.BorderBrushProperty, this.GetResourceObservable("RibbonPageBorderBrush"));

        Content = new StackPanel
        {
            Margin = new Thickness(24, 20, 24, 18),
            Spacing = 12,
            Children =
            {
                new TextBlock { Classes = { "dialog-hint" }, Text = _loc["Scan.Intro"] },
                Captioned(_loc["Scan.Device"], deviceRow, 0),
                options,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { _start, _stop, _status } },
                _count,
                preview,
                new StackPanel { Spacing = 4, Children = { _newDocument, _append, _ocr } },
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
                    Children = { _cancel, _ok },
                },
            },
        };

        _refresh.Click += (_, _) => _ = ListDevicesAsync();
        _device.SelectionChanged += (_, _) => UpdateState();
        _start.Click += (_, _) => _ = ScanAsync();
        _stop.Click += (_, _) => _scan?.Cancel();
        _ok.Click += (_, _) => Accept();
        _cancel.Click += (_, _) => Close(null);
        this.WireAcceptCancel(Accept, () => Close(null));
        Opened += (_, _) => _ = ListDevicesAsync();
        Closed += (_, _) =>
        {
            _scan?.Cancel(); // the sheet being read finishes on the scan thread; its page is dropped
            foreach (var (_, thumb) in _pages) thumb?.Dispose();
        };
        UpdateState();
    }

    public static Task<ScanChoice?> ShowAsync(Window owner, IScannerService scanner, ScanPrompt prompt) =>
        new ScanDialog(scanner, prompt).ShowDialog<ScanChoice?>(owner);

    private static StackPanel Captioned(string caption, Control control, int column)
    {
        var panel = new StackPanel { Spacing = 3, Children = { new TextBlock { Classes = { "caption" }, Text = caption }, control } };
        Grid.SetColumn(panel, column);
        return panel;
    }

    private ScannerDevice? Device => _device.SelectedIndex >= 0 && _device.SelectedIndex < _devices.Count ? _devices[_device.SelectedIndex] : null;

    private ScanSettings Settings => new(
        _source.SelectedIndex == 1 ? ScanSource.Feeder : ScanSource.Flatbed,
        (ScanColorMode)Math.Clamp(_color.SelectedIndex, 0, 2),
        ScanSettings.Resolutions[Math.Clamp(_dpi.SelectedIndex, 0, ScanSettings.Resolutions.Count - 1)]);

    private bool Scanning => _scan is not null;

    private void UpdateState()
    {
        var idle = !Scanning && !_listing;
        _device.IsEnabled = _refresh.IsEnabled = _source.IsEnabled = _color.IsEnabled = _dpi.IsEnabled = idle;
        _start.IsEnabled = idle && Device is not null;
        _stop.IsVisible = Scanning;
        _ok.IsEnabled = idle && _pages.Count > 0;
        _empty.IsVisible = _pages.Count == 0;
        _count.Text = _loc.Format("Scan.Count", _pages.Count);
    }

    private async Task ListDevicesAsync()
    {
        if (_listing || Scanning) return;
        _listing = true;
        _status.Text = _loc["Scan.Searching"];
        UpdateState();
        try
        {
            var keep = Device?.Id ?? _preferredDevice;
            _devices = await _scanner.ListDevicesAsync();
            _device.ItemsSource = _devices.Select(d => d.Name).ToList();
            var index = _devices.ToList().FindIndex(d => d.Id == keep);
            _device.SelectedIndex = _devices.Count == 0 ? -1 : Math.Max(0, index);
            _status.Text = _devices.Count == 0 ? _loc["Scan.NoDevices"] : "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _devices = [];
            _device.ItemsSource = null;
            _status.Text = ErrorText(ex);
        }
        finally
        {
            _listing = false;
            UpdateState();
        }
    }

    private async Task ScanAsync()
    {
        if (Scanning || _listing || Device is not { } device) return;
        var settings = Settings;
        var cts = _scan = new CancellationTokenSource();
        var before = _pages.Count;
        _status.Text = _loc["Scan.Scanning"];
        UpdateState();
        try
        {
            await foreach (var page in _scanner.ScanAsync(device, settings, cts.Token))
            {
                if (cts.IsCancellationRequested && !IsVisible) break; // closed meanwhile
                AddPage(page);
                _status.Text = _loc.Format("Scan.ScanningPage", _pages.Count - before + 1);
                UpdateState();
            }
            _status.Text = _loc.Format("Scan.Done", _pages.Count - before);
        }
        catch (OperationCanceledException)
        {
            _status.Text = _loc.Format("Scan.Stopped", _pages.Count - before);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The pages read before the failure stay: a jam on sheet 9 does not cost the first 8.
            _status.Text = ErrorText(ex);
        }
        finally
        {
            _scan = null;
            cts.Dispose();
            UpdateState();
        }
    }

    private string ErrorText(Exception ex) => ex is ScanException scan
        ? scan.Reason switch
        {
            ScanError.Unavailable => _loc["Scan.Error.Unavailable"],
            ScanError.NoPaper => _loc["Scan.Error.NoPaper"],
            ScanError.Offline => _loc["Scan.Error.Offline"],
            ScanError.Busy => _loc["Scan.Error.Busy"],
            ScanError.PaperJam => _loc["Scan.Error.PaperJam"],
            ScanError.CoverOpen => _loc["Scan.Error.CoverOpen"],
            ScanError.SourceUnavailable => _loc["Scan.Error.SourceUnavailable"],
            _ => _loc.Format("Scan.Error.Failed", scan.Detail),
        }
        : _loc.Format("Scan.Error.Failed", ex.Message);

    private void AddPage(ScannedPage page)
    {
        Bitmap? thumb = null;
        try
        {
            using var stream = new MemoryStream(page.Image);
            thumb = Bitmap.DecodeToHeight(stream, (int)(ThumbHeight * 2));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No preview for an image that can't be decoded here; the conversion says what is wrong with it.
        }
        _pages.Add((page, thumb));
        RebuildStrip();
    }

    private void RemovePage(ScannedPage page)
    {
        var index = _pages.FindIndex(p => ReferenceEquals(p.Page, page));
        if (index < 0 || Scanning) return;
        _pages[index].Thumb?.Dispose();
        _pages.RemoveAt(index);
        RebuildStrip();
        UpdateState();
    }

    private void RebuildStrip()
    {
        _strip.Children.Clear();
        for (var i = 0; i < _pages.Count; i++)
        {
            var (page, thumb) = _pages[i];
            var remove = new Button
            {
                Content = "✕", Padding = new Thickness(6, 1), FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTip.SetTip(remove, _loc["Scan.RemovePage"]);
            remove.Click += (_, _) => RemovePage(page);
            var frame = new Border
            {
                Background = Brushes.White, BorderThickness = new Thickness(1), Height = ThumbHeight, MinWidth = 60,
                Child = thumb is null ? null : new Image { Source = thumb, Height = ThumbHeight - 2, Stretch = Stretch.Uniform },
            };
            frame.Bind(Border.BorderBrushProperty, this.GetResourceObservable("RibbonPageBorderBrush"));
            _strip.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    frame,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { new TextBlock { Text = (i + 1).ToString(), VerticalAlignment = VerticalAlignment.Center }, remove },
                    },
                },
            });
        }
    }

    private void Accept()
    {
        if (!_ok.IsEnabled) return;
        Close(new ScanChoice(
            _pages.Select(p => p.Page).ToList(),
            _append.IsChecked == true && _append.IsEnabled ? ScanDestination.Append : ScanDestination.NewDocument,
            _ocr.IsChecked == true,
            Device?.Id,
            Settings));
    }
}
