using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace SetuLAN.Desktop.Services;

/// <summary>
/// Generates live QR codes for the local SetuLAN pairing URL using QRCoder (zero external/internet calls).
/// </summary>
public static class QrCodeService
{
    public static byte[] GeneratePngBytes(string payload, int pixelsPerModule = 10)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.Q);
        using var qrCode = new PngByteQRCode(data);
        return qrCode.GetGraphic(pixelsPerModule);
    }

    public static BitmapImage GenerateBitmapImage(string payload, int pixelsPerModule = 10)
    {
        var bytes = GeneratePngBytes(payload, pixelsPerModule);
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
