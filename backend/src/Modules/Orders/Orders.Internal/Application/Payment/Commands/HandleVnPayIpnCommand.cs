using System.Text.Json;
using Orders.Internal.Application.Payment.Dtos;

namespace Orders.Internal.Application.Payment.Commands;

/// <summary>
/// Command for handling VNPay IPN (Instant Payment Notification).
/// </summary>
internal sealed record HandleVnPayIpnCommand(
    string TxnRef,
    string SecureHash,
    IReadOnlyDictionary<string, string> Parameters,
    string IdempotencyKey)
{
    public static HandleVnPayIpnCommand FromRequest(VnPayIpnRequest request, string idempotencyKey)
        => new(request.TxnRef, request.SecureHash, request.Parameters, idempotencyKey);
}

/// <summary>
/// Result of handling VNPay IPN.
/// </summary>
internal sealed record HandleVnPayIpnResult(
    string RspCode,
    string Message)
{
    public static HandleVnPayIpnResult Success(string message = "Confirm Success") => new("00", message);
    public static HandleVnPayIpnResult InvalidSignature() => new("97", "Invalid signature");
    public static HandleVnPayIpnResult OrderNotFound() => new("01", "Order not found");
    public static HandleVnPayIpnResult InvalidAmount() => new("04", "Invalid amount");
    public static HandleVnPayIpnResult ReservationExpired() => new("99", "Reservation expired");
    public static HandleVnPayIpnResult Duplicate() => new("00", "Confirm Success (duplicate)");
}