namespace Orders.Internal.PaymentServices;

/// <summary>
/// Cấu hình cổng thanh toán VNPay và MoMo.
/// Các giá trị secret không được commit vào source — dùng dotnet user-secrets hoặc biến môi trường.
/// </summary>
internal sealed class PaymentOptions
{
    public const string SectionName = "Payment";

    /// <summary>
    /// "Simulated" = mock thanh toán (mặc định, dùng dev local). "Live" = thật VNPay/MoMo.
    /// </summary>
    public string Mode { get; set; } = "Simulated";

    public VnPayOptions VnPay { get; set; } = new();
    public MoMoOptions MoMo { get; set; } = new();
    public WebhookRetentionOptions WebhookRetention { get; set; } = new();
}

internal sealed class VnPayOptions
{
    /// <summary>Mã định danh merchant (TmnCode) từ VNPay sandbox/devreg.</summary>
    public string TmnCode { get; set; } = string.Empty;

    /// <summary>Chuỗi bí mật (HashSecret) từ VNPay sandbox/devreg.</summary>
    public string HashSecret { get; set; } = string.Empty;

    /// <summary>URL tạo thanh toán sandbox. Mặc định là sandbox VNPay.</summary>
    public string CreateUrl { get; set; } = "https://sandbox.vnpayment.vn/paymentv2/vpcpay.html";

    /// <summary>URL IPN nhận callback từ VNPay (được host cấu hình trên máy chủ).</summary>
    public string ReturnUrl { get; set; } = string.Empty;

    /// <summary>URL IPN nhận callback từ VNPay (được host cấu hình trên máy chủ).</summary>
    public string IpvUrl { get; set; } = string.Empty;
}

internal sealed class MoMoOptions
{
    /// <summary>Mã đối tác từ MoMo developers.</summary>
    public string PartnerCode { get; set; } = string.Empty;

    /// <summary>Access key từ MoMo developers.</summary>
    public string AccessKey { get; set; } = string.Empty;

    /// <summary>Chuỗi bí mật (SecretKey) từ MoMo developers.</summary>
    public string SecretKey { get; set; } = string.Empty;

    /// <summary>URL tạo thanh toán MoMo v2.</summary>
    public string CreateUrl { get; set; } = "https://test-payment.momo.vn/v2/gateway/api/create";

    /// <summary>URL nhận callback từ MoMo (IPN).</summary>
    public string ReturnUrl { get; set; } = string.Empty;

    /// <summary>URL redirect sau khi khách hàng thanh toán xong trên MoMo app.</summary>
    public string NotifyUrl { get; set; } = string.Empty;
}

/// <summary>
/// Cấu hình chính sách lưu giữ và dọn dẹp PaymentWebhookLog.
/// </summary>
internal sealed class WebhookRetentionOptions
{
    /// <summary>
    /// Số ngày lưu giữ log webhook (mặc định 90 ngày).
    /// Thiết lập 0 để tắt worker dọn dẹp.
    /// </summary>
    public int RetentionDays { get; set; } = 90;

    /// <summary>
    /// Kích thước batch xóa mỗi lần (mặc định 1000).
    /// Giảm giá trị nếu ExecuteDeleteAsync khóa bảng quá lâu.
    /// </summary>
    public int BatchSize { get; set; } = 1000;

    /// <summary>
    /// Khoảng thời gian chạy worker (mặc định 24 giờ).
    /// </summary>
    public TimeSpan RunInterval { get; set; } = TimeSpan.FromHours(24);
}