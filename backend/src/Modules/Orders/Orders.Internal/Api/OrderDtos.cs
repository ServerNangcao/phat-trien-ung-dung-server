namespace Orders.Internal.Api;

internal sealed record CheckoutOrderRequest(
    Guid ReservationId,
    string? Name = null,
    string? Email = null,
    string? Phone = null);

internal sealed record CreateRefundBody(
    Guid OrderId,
    string Reason);
