using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Orders.Internal.Application.Payment.Dtos;

internal sealed record VnPayIpnRequest
{
    public required string TxnRef { get; init; }
    public required string SecureHash { get; init; }
    public required IReadOnlyDictionary<string, string> Parameters { get; init; }

    public static VnPayIpnRequest FromHttpContext(HttpContext context)
    {
        var query = context.Request.Query;
        var paramsDict = query.ToDictionary(k => k.Key, v => v.Value.ToString());
        var secureHash = paramsDict.GetValueOrDefault("vnp_SecureHash", "");
        var txnRef = paramsDict.GetValueOrDefault("vnp_TxnRef", "");
        return new VnPayIpnRequest
        {
            TxnRef = txnRef,
            SecureHash = secureHash,
            Parameters = paramsDict
        };
    }
}

internal sealed record VnPayIpnResult
{
    public required string RspCode { get; init; }
    public required string Message { get; init; }

    public static VnPayIpnResult Success(string message = "Confirm Success") => new() { RspCode = "00", Message = message };
    public static VnPayIpnResult InvalidSignature() => new() { RspCode = "97", Message = "Invalid signature" };
    public static VnPayIpnResult OrderNotFound() => new() { RspCode = "01", Message = "Order not found" };
    public static VnPayIpnResult InvalidAmount() => new() { RspCode = "04", Message = "Invalid amount" };
    public static VnPayIpnResult ReservationExpired() => new() { RspCode = "99", Message = "Reservation expired" };
    public static VnPayIpnResult Duplicate() => new() { RspCode = "00", Message = "Confirm Success (duplicate)" };
}

internal sealed record MoMoIpnRequest
{
    public required string OrderId { get; init; }
    public required string Signature { get; init; }
    public required string Body { get; init; }
    public required IReadOnlyDictionary<string, string> Parameters { get; init; }

    public static MoMoIpnRequest FromHttpContext(HttpContext context, string body, IReadOnlyDictionary<string, string> paramsDict)
    {
        var signature = paramsDict.GetValueOrDefault("signature", "");
        var orderId = paramsDict.GetValueOrDefault("orderId", "");
        return new MoMoIpnRequest
        {
            OrderId = orderId,
            Signature = signature,
            Body = body,
            Parameters = paramsDict
        };
    }
}

internal sealed record MoMoIpnResult
{
    public required int ResultCode { get; init; }
    public required string Message { get; init; }

    public static MoMoIpnResult Success(string message = "Confirm Success") => new() { ResultCode = 0, Message = message };
    public static MoMoIpnResult InvalidSignature() => new() { ResultCode = -1, Message = "Invalid signature" };
    public static MoMoIpnResult OrderNotFound() => new() { ResultCode = -1, Message = "Order not found" };
    public static MoMoIpnResult InvalidAmount() => new() { ResultCode = -1, Message = "Invalid amount" };
    public static MoMoIpnResult ReservationExpired() => new() { ResultCode = -1, Message = "Reservation expired" };
    public static MoMoIpnResult Duplicate() => new() { ResultCode = 0, Message = "Confirm Success (duplicate)" };
}

internal sealed record CreateVnPayPaymentRequest
{
    public required Guid OrderId { get; init; }
    public string? BankCode { get; init; }
}

internal sealed record CreateVnPayPaymentResult
{
    public required string PaymentUrl { get; init; }
}

internal sealed record CreateMoMoPaymentRequest
{
    public required Guid OrderId { get; init; }
}

internal sealed record CreateMoMoPaymentResult
{
    public required string PayUrl { get; init; }
    public required string OrderId { get; init; }
    public required string RequestId { get; init; }
    public required long Amount { get; init; }
    public required string Signature { get; init; }
    public required IReadOnlyDictionary<string, string> FormFields { get; init; }
}
