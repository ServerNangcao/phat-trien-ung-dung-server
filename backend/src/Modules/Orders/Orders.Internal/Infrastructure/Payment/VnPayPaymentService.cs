using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orders.Internal.Domain;

namespace Orders.Internal.PaymentServices;

/// <summary>
/// Dịch vụ tạo URL thanh toán VNPay và xác minh IPN (instant payment notification).
/// Tham khảo: https://sandbox.vnpayment.vn/documents/dathongbao
/// </summary>
internal sealed class VnPayPaymentService
{
    private readonly VnPayOptions _options;
    private readonly ILogger<VnPayPaymentService> _logger;

    public VnPayPaymentService(
        IOptions<VnPayOptions> options,
        ILogger<VnPayPaymentService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Tạo URL thanh toán VNPay sandbox/live.
    /// Tất cả tham số được sắp xếp theo key, giá trị được URL-encode, rồi ký HMAC-SHA512.
    /// </summary>
    public string CreatePaymentUrl(
        string txnRef,
        decimal amountVnd,
        string orderInfo,
        string returnUrl,
        string ipnUrl,
        string? locale = null,
        string? bankCode = null)
    {
        if (string.IsNullOrWhiteSpace(_options.TmnCode))
            throw new InvalidOperationException("VNPay chưa cấu hình TmnCode (Payment:VnPay:TmnCode).");
        if (string.IsNullOrWhiteSpace(_options.HashSecret))
            throw new InvalidOperationException("VNPay chưa cấu hình HashSecret (Payment:VnPay:HashSecret).");

        var vndAmount = (long)Math.Round(amountVnd * 100); // VNPay yêu cầu amount = VND × 100

       var parameters = new SortedDictionary<string, string>
       {
           ["vnp_Version"] = "2.1.0",
           ["vnp_Command"] = "pay",
            ["vnp_TmnCode"] = _options.TmnCode,
            ["vnp_Amount"] = vndAmount.ToString(CultureInfo.InvariantCulture),
            ["vnp_CreateDate"] = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
            ["vnp_CurrCode"] = "VND",
            ["vnp_IpAddr"] = "127.0.0.1",
            ["vnp_Locale"] = locale ?? "vn",
            ["vnp_OrderInfo"] = orderInfo,
            ["vnp_OrderType"] = "billpayment",
            ["vnp_ReturnUrl"] = returnUrl,
            ["vnp_TxnRef"] = txnRef,
            ["vnp_ExpireDate"] = DateTime.UtcNow.AddMinutes(15).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
       };

        if (!string.IsNullOrWhiteSpace(bankCode))
            parameters["vnp_BankCode"] = bankCode;
        if (!string.IsNullOrWhiteSpace(ipnUrl))
            parameters["vnp_IpnUrl"] = ipnUrl;

        var rawData = BuildRawData(parameters);
        var secureHash = HmacSha512(_options.HashSecret, rawData);

        parameters["vnp_SecureHash"] = secureHash;
        parameters["vnp_SecureHashType"] = "SHA512";

        var query = string.Join("&", parameters.Select(kv => kv.Key + "=" + EncodeVnpayValue(kv.Value)));
        return $"{_options.CreateUrl}?{query}";
    }

    /// <summary>
    /// Xác minh chữ ký IPN từ VNPay. Trả về true nếu chữ ký hợp lệ.
    /// Chữ ký được tính trên tất cả tham số TRỪ vnp_SecureHash, với giá trị không rỗng,
    /// được sắp xếp theo key, nối bằng &, giá trị URL-encoded.
    /// </summary>
    public bool VerifyIpnSignature(IDictionary<string, string> ipnParams, string secureHash)
    {
        var dataToSign = new SortedDictionary<string, string>();
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "vnp_SecureHash", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(kv.Value))
                continue;
            dataToSign[kv.Key] = kv.Value;
        }

        var rawData = BuildRawData(dataToSign);
        var expectedHash = HmacSha512(_options.HashSecret, rawData);

        return string.Equals(expectedHash, secureHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Trích xuất mã giao dịch VNPay từ tham số IPN (vnp_TransactionNo).
    /// </summary>
    public static string? GetTransactionNo(IDictionary<string, string> ipnParams) =>
        ipnParams.TryGetValue("vnp_TransactionNo", out var txnNo) ? txnNo : null;

    /// <summary>
    /// Trích xuất mã phản hồi từ VNPay IPN. "00" = thành công.
    /// </summary>
    public static string? GetResponseCode(IDictionary<string, string> ipnParams) =>
        ipnParams.TryGetValue("vnp_ResponseCode", out var code) ? code : null;

    /// <summary>
    /// Trích xuất số tiền đã thanh toán (đã chia 100 để về VND thực tế).
    /// </summary>
    public static decimal? GetAmountVnd(IDictionary<string, string> ipnParams)
    {
        if (!ipnParams.TryGetValue("vnp_Amount", out var amountStr))
            return null;
        if (!long.TryParse(amountStr, out var rawAmount))
            return null;
        return rawAmount / 100m;
    }

    internal static string BuildRawData(IDictionary<string, string> parameters)
    {
        return string.Join("&", parameters.Select(kv => kv.Key + "=" + kv.Value));
    }

    internal static string HmacSha512(string key, string data)
    {
        using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(key));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// VNPay yêu cầu giá trị được URL-encode theo quy tắc: space thành '+', các ký tự đặc biệt
    /// được mã hóa theo RFC 3986 (giống URLSearchParams của trình duyệt).
    /// </summary>
    private static string EncodeVnpayValue(string value)
    {
       var encoded = new StringBuilder();
       foreach (var c in value)
       {
           if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '~')
               encoded.Append(c);
           else if (c == ' ')
               encoded.Append('+');
           else
           {
               var bytes = Encoding.UTF8.GetBytes(new[] { c });
               foreach (var b in bytes)
                    encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
           }
       }

        return encoded.ToString();
    }
}

// Test helpers (internal for Unit.Tests via InternalsVisibleTo)
internal static class VnPayTestHelpers
{
    /// <summary>
    /// Builds raw data for signing exactly like VerifyIpnSignature does:
    /// - Excludes vnp_SecureHash key
    /// - Excludes empty/whitespace values
    /// - Sorts keys alphabetically (using default SortedDictionary comparer)
    /// - Does NOT URL-encode values (the service builds raw data without encoding)
    /// </summary>
    public static string BuildRawDataForTest(IDictionary<string, string> parameters)
    {
        var dataToSign = new SortedDictionary<string, string>();
        foreach (var kv in parameters)
        {
            if (string.Equals(kv.Key, "vnp_SecureHash", StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.IsNullOrWhiteSpace(kv.Value))
                continue;
            dataToSign[kv.Key] = kv.Value;
        }
        // Replicate BuildRawData logic: join key=value with &
        return string.Join("&", dataToSign.Select(kv => kv.Key + "=" + kv.Value));
    }

    public static string HmacSha512ForTest(string key, string data)
    {
        using var hmac = new System.Security.Cryptography.HMACSHA512(System.Text.Encoding.UTF8.GetBytes(key));
        var hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(data));
        return System.Convert.ToHexString(hash).ToLowerInvariant();
    }
}
