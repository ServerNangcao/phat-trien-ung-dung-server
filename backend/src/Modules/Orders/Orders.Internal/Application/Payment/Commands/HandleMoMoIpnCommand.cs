using Orders.Internal.Application.Payment.Dtos;

namespace Orders.Internal.Application.Payment.Commands;

/// <summary>
/// Command for handling MoMo IPN (Instant Payment Notification).
/// </summary>
internal sealed record HandleMoMoIpnCommand(
    string OrderId,
    string Signature,
    string Body,
    IReadOnlyDictionary<string, string> Parameters,
    string IdempotencyKey)
{
    public static HandleMoMoIpnCommand FromRequest(MoMoIpnRequest request, string idempotencyKey)
        => new(request.OrderId, request.Signature, request.Body, request.Parameters, idempotencyKey);
}

/// <summary>
/// Result of handling MoMo IPN.
/// </summary>
internal sealed record HandleMoMoIpnResult(
    int ResultCode,
    string Message)
{
    public static HandleMoMoIpnResult Success(string message = "Confirm Success") => new(0, message);
    public static HandleMoMoIpnResult InvalidSignature() => new(-1, "Invalid signature");
    public static HandleMoMoIpnResult OrderNotFound() => new(-1, "Order not found");
    public static HandleMoMoIpnResult InvalidAmount() => new(-1, "Invalid amount");
    public static HandleMoMoIpnResult ReservationExpired() => new(-1, "Reservation expired");
    public static HandleMoMoIpnResult Duplicate() => new(0, "Confirm Success (duplicate)");
}