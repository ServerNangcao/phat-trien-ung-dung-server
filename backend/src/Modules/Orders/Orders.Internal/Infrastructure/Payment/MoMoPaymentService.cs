using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Orders.Internal.PaymentServices;

/// <summary>
/// Dịch vụ tạo URL thanh toán MoMo (v2) và xác minh IPN (instant payment notification).
/// Tham khảo: https://developers.momo.vn/#/docs/en/aiov2/?id=paymentapi
/// </summary>
internal sealed class MoMoPaymentService
{
    private readonly MoMoOptions _options;
    private readonly ILogger<MoMoPaymentService> _logger;

    public MoMoPaymentService(
        IOptions<MoMoOptions> options,
        ILogger<MoMoPaymentService> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Tạo yêu cầu thanh toán MoMo v2. Trả về đối tượng chứa payUrl (URL để điều hướng khách hàng)
    /// và các trường cần thiết để lưu lại (orderId, requestId, amount).
    /// Chữ ký HMAC-SHA256 được tính trên raw JSON body (theo thứ tự field trong docs MoMo).
    /// </summary>
    public MoMoCreateResult CreatePayment(
        string orderId,
        decimal amountVnd,
        string orderInfo,
        string redirectUrl,
        string returnUrl,
        string notifyUrl,
        string? requestId = null)
    {
        if (string.IsNullOrWhiteSpace(_options.PartnerCode))
            throw new InvalidOperationException("MoMo chưa cấu hình PartnerCode (Payment:MoMo:PartnerCode).");
        if (string.IsNullOrWhiteSpace(_options.AccessKey))
            throw new InvalidOperationException("MoMo chưa cấu hình AccessKey (Payment:MoMo:AccessKey).");
        if (string.IsNullOrWhiteSpace(_options.SecretKey))
            throw new InvalidOperationException("MoMo chưa cấu hình SecretKey (Payment:MoMo:SecretKey).");

        var reqId = requestId ?? Guid.NewGuid().ToString("N");
        var amount = (long)Math.Round(amountVnd); // MoMo nhận amount nguyên VND

        // MoMo v2 yêu cầu các field được sắp xếp theo thứ tự alphabet khi tính chữ ký
        // (kể cả notifyUrl), theo spec: https://developers.momo.vn/#/docs/en/payment-2-0
        const string requestType = "payWithMethod";
        var rawData =
            $"accessKey={_options.AccessKey}" +
            $"&amount={amount}" +
            $"&extraData=" +
            $"&notifyUrl={notifyUrl}" +
            $"&orderId={orderId}" +
            $"&orderInfo={orderInfo}" +
            $"&partnerCode={_options.PartnerCode}" +
            $"&redirectUrl={redirectUrl}" +
            $"&requestId={reqId}" +
            $"&requestType={requestType}" +
            $"&returnUrl={returnUrl}";

        var signature = HmacSha512(_options.SecretKey, rawData);

        var body = new Dictionary<string, object?>
        {
            ["partnerCode"] = _options.PartnerCode,
            ["accessKey"] = _options.AccessKey,
            ["requestId"] = reqId,
            ["amount"] = amount,
            ["orderId"] = orderId,
            ["orderInfo"] = orderInfo,
            ["redirectUrl"] = redirectUrl,
            ["returnUrl"] = returnUrl,
            ["notifyUrl"] = notifyUrl,
            ["extraData"] = string.Empty,
            ["signature"] = signature,
            ["requestType"] = requestType,
        };

        var json = JsonSerializer.Serialize(body);

        var formFields = body
            .Where(kv => kv.Value is not null)
            .ToDictionary(kv => kv.Key, kv => kv.Value!.ToString() ?? string.Empty);

        return new MoMoCreateResult
        {
            OrderId = orderId,
            RequestId = reqId,
            Amount = amount,
            OrderInfo = orderInfo,
            Signature = signature,
            RequestBody = json,
            CreateUrl = _options.CreateUrl,
            FormFields = formFields,
        };
    }

    /// <summary>
    /// Xác minh chữ ký IPN từ MoMo. MoMo gửi POST với JSON body có các field:
    /// partnerCode, orderId, requestId, amount, orderInfo, orderType, transId, resultCode,
    /// message, payType, responseTime, extraData, signature, ...
    /// </summary>
    public bool VerifyIpnSignature(IReadOnlyDictionary<string, string> ipnParams, string secureHash)
    {
        // MoMo IPN gửi body JSON, nhưng nếu nhận được dưới dạng query/form, ta vẫn cần
        // tính chữ ký trên các field theo thứ tự alphabet (trừ signature).
        var ordered = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ipnParams)
        {
            if (string.Equals(kv.Key, "signature", StringComparison.OrdinalIgnoreCase))
                continue;
            ordered[kv.Key] = kv.Value;
        }

        var rawData = string.Join("&", ordered.Select(kv => $"{kv.Key}={kv.Value}"));
        var expectedHash = HmacSha512(_options.SecretKey, rawData);

        return string.Equals(expectedHash, secureHash, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Trích xuất mã giao dịch MoMo từ IPN (transId).
    /// </summary>
    public static string? GetTransactionNo(IReadOnlyDictionary<string, string> ipnParams) =>
        ipnParams.TryGetValue("transId", out var txnNo) ? txnNo : null;

    /// <summary>
    /// Trích xuất mã phản hồi từ MoMo IPN. resultCode = "0" nghĩa là thành công.
    /// </summary>
    public static string? GetResponseCode(IReadOnlyDictionary<string, string> ipnParams) =>
        ipnParams.TryGetValue("resultCode", out var code) ? code : null;

    /// <summary>
    /// Trích xuất số tiền đã thanh toán từ MoMo IPN (đã là VND thực tế).
    /// </summary>
    public static decimal? GetAmountVnd(IReadOnlyDictionary<string, string> ipnParams)
    {
        if (!ipnParams.TryGetValue("amount", out var amountStr))
            return null;
        if (!decimal.TryParse(amountStr, out var amount))
            return null;
        return amount;
    }

    /// <summary>
    /// Giải JSON body IPN của MoMo về dict string (giữ nguyên giá trị gốc để tính chữ ký:
    /// number giữ raw text, object/array giữ compact JSON, string được decode).
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseIpnJson(string body)
    {
        Dictionary<string, string> result = new();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                switch (prop.Value.ValueKind)
                {
                    case JsonValueKind.String:
                        result[prop.Name] = prop.Value.GetString() ?? string.Empty;
                        break;
                    case JsonValueKind.Number:
                    case JsonValueKind.Object:
                    case JsonValueKind.Array:
                        result[prop.Name] = prop.Value.GetRawText();
                        break;
                    case JsonValueKind.Null:
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        result[prop.Name] = prop.Value.GetRawText();
                        break;
                }
            }
        }
        return result;
    }

    /// <summary>
    /// MoMo v2 dùng HMAC-SHA512 cho cả chữ ký create request lẫn IPN.
    /// </summary>
    internal static string HmacSha512(string key, string data)
    {
        using var hmac = new HMACSHA512(Encoding.UTF8.GetBytes(key));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

// Test helpers (internal for Unit.Tests via InternalsVisibleTo)
internal static class MoMoTestHelpers
{
    public static string HmacSha512ForTest(string key, string data) => MoMoPaymentService.HmacSha512(key, data);
    public static IReadOnlyDictionary<string, string> ParseIpnJsonForTest(string body) => MoMoPaymentService.ParseIpnJson(body);
}

/// <summary>
/// Kết quả tạo yêu cầu thanh toán MoMo.
/// </summary>
internal sealed class MoMoCreateResult
{
    public string OrderId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string OrderInfo { get; set; } = string.Empty;
    public string Signature { get; set; } = string.Empty;
    public string RequestBody { get; set; } = string.Empty;
    public string CreateUrl { get; set; } = string.Empty;
    /// <summary>Fields cho frontend render form HTML POST về MoMo endpoint.</summary>
    public Dictionary<string, string> FormFields { get; set; } = new();
}
