using Orders.Internal.Domain;

namespace Orders.Internal.Application.Payment;

/// <summary>
/// Kết quả xử lý state machine thanh toán.
/// </summary>
internal sealed record PaymentStateResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public Order? UpdatedOrder { get; init; }
    public Domain.Payment? CreatedPayment { get; init; }
    public RefundRequest? CreatedRefund { get; init; }

    public static PaymentStateResult Swallowed(string reason) => new() { Success = true, Message = reason };
    public static PaymentStateResult AlreadyProcessed(string status) => new() { Success = true, Message = $"Already {status}" };
    public static PaymentStateResult InvalidState(string status) => new() { Success = false, Message = $"Invalid state: {status}" };
    public static PaymentStateResult OrderNotFound() => new() { Success = false, Message = "Order not found" };
    public static PaymentStateResult ReservationExpired() => new() { Success = false, Message = "Reservation expired" };
    public static PaymentStateResult AmountMismatch() => new() { Success = false, Message = "Amount mismatch" };
}