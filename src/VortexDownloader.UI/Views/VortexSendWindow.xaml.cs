using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using QRCoder;
using VortexDownloader.UI.Services;
using VortexDownloader.UI.ViewModels;

namespace VortexDownloader.UI.Views;

/// <summary>The view of <see cref="PhoneLink"/>. Closing it does not stop the link.</summary>
public partial class VortexSendWindow : Window
{
    private readonly PhoneLink _link;

    public VortexSendWindow(PhoneLink link)
    {
        InitializeComponent();
        _link = link;
        ReceivedList.ItemsSource = link.Received;
        link.Changed += Refresh;
        Closed += (_, _) => link.Changed -= Refresh;
        Refresh();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ThemeManager.ApplyDwmDarkMode(this, ThemeManager.CurrentTheme == "Dark");
    }

    private void Refresh()
    {
        EnabledCheck.IsChecked = AppSettings.Current.PhoneLinkEnabled;
        ErrorText.Text = _link.Error ?? "";
        ErrorText.Visibility = _link.Error == null ? Visibility.Collapsed : Visibility.Visible;
        LinkPanel.Visibility = _link.Url == null ? Visibility.Collapsed : Visibility.Visible;
        QrImage.Source = _link.Url == null ? null : RenderQr(_link.Url);
        UrlText.Text = _link.Url ?? "";
        FingerprintText.Text = _link.Fingerprint ?? "";
        InboxText.Text = PhoneLink.InboxFolder;
        OutboxList.ItemsSource = _link.Outbox.Items;
    }

    private void Offer(IEnumerable<string> paths)
    {
        var all = paths.ToList();
        foreach (string path in all) _link.Outbox.Add(path);
        OutboxList.ItemsSource = _link.Outbox.Items;
        StatusText.Text = all.Any(Directory.Exists) ? "Klasörler gönderilemez; içindeki dosyaları seç."
            : _link.Url == null ? "Dosyalar eklendi. Telefonun görebilmesi için bağlantıyı aç."
            : "Telefondaki sayfada çıkar, oradan indirirsin.";
    }

    private static BitmapImage RenderQr(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(data);
        using var stream = new MemoryStream(png.GetGraphic(8));
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // decode now so the stream can be disposed
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    // Checked/Unchecked instead of Click: screen readers toggle without a click. Refresh() also lands here, hence the guard.
    private void Enabled_Changed(object sender, RoutedEventArgs e)
    {
        bool enabled = EnabledCheck.IsChecked == true;
        if (enabled != AppSettings.Current.PhoneLinkEnabled) _link.SetEnabled(enabled);
    }

    private void Forget_Click(object sender, RoutedEventArgs e)
    {
        if (ConfirmDialog.Ask(this, "Telefon unutulsun mu?", "Eski QR kodu ve ana ekran kısayolu çalışmaz. Telefonda yeni kodu okutman gerekir.", null, "Unut"))
            _link.Forget();
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) Offer(paths);
    }

    private void Pick_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Telefona gönderilecek dosyalar" };
        if (dialog.ShowDialog(this) == true) Offer(dialog.FileNames);
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        _link.Outbox.Remove((string)((FrameworkElement)sender).Tag);
        OutboxList.ItemsSource = _link.Outbox.Items;
    }

    private void Show_Click(object sender, RoutedEventArgs e) => MainViewModel.OpenInExplorer((string)((FrameworkElement)sender).Tag);

    private void OpenInbox_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(PhoneLink.InboxFolder);
            Process.Start(new ProcessStartInfo(PhoneLink.InboxFolder) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            InboxText.Text = $"Klasör açılamadı: {ex.Message}";
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
