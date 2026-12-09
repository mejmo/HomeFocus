using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using HomeFocus.App.Localization;
using HomeFocus.App.Services;
using HomeFocus.Core.Sync;
using QRCoder;

namespace HomeFocus.App.Views;

/// <summary>Shows the pairing QR code with a countdown and closes itself once a phone has paired.</summary>
public partial class PairPhoneDialog : Window
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private PairingOffer? _offer;
    private bool _paired;

    private PairPhoneDialog()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
    }

    /// <summary>Opens a pairing offer and shows it; true when a phone paired.</summary>
    public static bool ShowFor(Window? owner)
    {
        var d = new PairPhoneDialog();
        if (owner is { IsVisible: true }) d.Owner = owner;
        else d.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var s = AppServices.Instance;
        s.PhoneSync!.Paired += d.OnPaired;
        try
        {
            d.NewOffer();
            d.ShowDialog();
        }
        finally
        {
            if (s.PhoneSync is { } sync) sync.Paired -= d.OnPaired;
            s.PhonePairing.Close();
            d._timer.Stop();
        }
        return d._paired;
    }

    private void NewOffer()
    {
        var s = AppServices.Instance;
        var hosts = LanAddresses.Private().Take(4).ToList();
        _offer = s.PhonePairing.Open();
        var uri = _offer.QrUri(hosts, s.PhoneSync!.Port, s.SyncFingerprint!, Environment.MachineName);
        QrImage.Source = Render(uri);
        QrImage.Opacity = 1;
        NewCodeButton.Visibility = Visibility.Collapsed;
        AddressText.Text = hosts.Count > 0
            ? Loc.F("phones.addresses", string.Join(", ", hosts), s.PhoneSync.Port)
            : Loc.T("phones.noNetwork");
        Tick();
        _timer.Start();
    }

    private void Tick()
    {
        if (_paired || _offer is null) return;
        var left = _offer.ExpiresUtc - DateTime.UtcNow;
        if (_offer.IsOpen && left > TimeSpan.Zero)
        {
            StatusText.Text = Loc.F("phones.validFor", $"{(int)left.TotalMinutes}:{left.Seconds:00}");
            return;
        }
        _timer.Stop();
        QrImage.Opacity = 0.12;
        StatusText.Text = Loc.T("phones.expired");
        NewCodeButton.Visibility = Visibility.Visible;
    }

    private void OnPaired(string deviceId, string name) => Dispatcher.BeginInvoke(() =>
    {
        _paired = true;
        _timer.Stop();
        DoneText.Text = Loc.F("phones.pairedOk", name);
        Done.Visibility = Visibility.Visible;
        StatusText.Text = "";
        var close = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        close.Tick += (_, _) => { close.Stop(); if (IsVisible) Close(); };
        close.Start();
    });

    /// <summary>The QR code as crisp vector squares (dark on white, 4-module quiet zone from the frame's padding).</summary>
    private static DrawingImage Render(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var m = data.ModuleMatrix;
        var geometry = new GeometryGroup { FillRule = FillRule.Nonzero };
        // QRCoder includes a 4-module quiet zone in the matrix; the white frame already provides margin, so skip it
        const int quiet = 4;
        var size = m.Count - 2 * quiet;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (m[y + quiet][x + quiet]) geometry.Children.Add(new RectangleGeometry(new Rect(x, y, 1, 1)));
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        drawing.Children.Add(new GeometryDrawing(Brushes.Black, null, geometry));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private void NewCode_Click(object sender, RoutedEventArgs e) => NewOffer();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
