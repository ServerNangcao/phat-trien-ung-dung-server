using QRCoder;

namespace Ticketing.Infrastructure.Core;

/// <summary>
/// Helper tạo ảnh mã QR định dạng PNG dùng chung cho Ticketing và Notifications.
/// </summary>
public static class QrCodeHelper
{
    public static byte[] GeneratePngBytes(string payload, int pixelsPerModule = 10)
    {
        var safePayload = string.IsNullOrEmpty(payload) ? "INVALID" : payload;
        using var generator = new QRCodeGenerator();
        using var qrData = generator.CreateQrCode(safePayload, QRCodeGenerator.ECCLevel.Q);
        using var pngQr = new PngByteQRCode(qrData);
        return pngQr.GetGraphic(pixelsPerModule);
    }
}
