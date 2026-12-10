using Orders.Internal.Application.Payment.Dtos;

namespace Orders.Internal.Application.Payment.Commands;

/// <summary>
/// Command for creating a VNPay payment URL.
/// </summary>
internal sealed record CreateVnPayPaymentCommand(
    Guid OrderId,
    string? BankCode,
    string ReturnUrl,
    string IpvUrl,
    string CurrentUserId)
{
    public static CreateVnPayPaymentCommand FromRequest(CreateVnPayPaymentRequest request, string returnUrl, string ipnUrl, string currentUserId)
        => new(request.OrderId, request.BankCode, returnUrl, ipnUrl, currentUserId);
}

/// <summary>
/// Result of creating a VNPay payment.
/// </summary>
internal sealed record CreateVnPayPaymentResult(
    string PaymentUrl)
{
    public static CreateVnPayPaymentResult Success(string paymentUrl) => new(paymentUrl);
}