using Orders.Internal.Domain;

namespace Orders.Internal.Api;

internal static class OrderFormatting
{
    internal static string FormatOrderCode(Guid orderId) =>
        $"ORD-{orderId.ToString("N")[..8].ToUpperInvariant()}";

    internal static string MapUiRefundStatus(string rawStatus) => rawStatus switch
    {
        RefundStatus.Refunded => RefundStatus.Approved,
        _ => rawStatus
    };

    internal static string MapPaymentStatus(string orderStatus) => orderStatus switch
    {
        OrderStatus.Paid => "Paid",
        OrderStatus.Refunded => "Refunded",
        OrderStatus.PaidAfterExpiry => "Refunded",
        OrderStatus.Expired => "Expired",
        OrderStatus.Cancelled => "Cancelled",
        _ => "Pending"
    };
}
