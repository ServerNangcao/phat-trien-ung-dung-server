using Orders.Internal.Application.Payment.Dtos;

namespace Orders.Internal.Application.Payment.Commands;

/// <summary>
/// Command for creating a MoMo payment request.
/// </summary>
internal sealed record CreateMoMoPaymentCommand(
    Guid OrderId,
    string RedirectUrl,
    string NotifyUrl,
    string CurrentUserId)
{
    public static CreateMoMoPaymentCommand FromRequest(CreateMoMoPaymentRequest request, string redirectUrl, string notifyUrl, string currentUserId)
        => new(request.OrderId, redirectUrl, notifyUrl, currentUserId);
}

/// <summary>
/// Result of creating a MoMo payment.
/// </summary>
internal sealed record CreateMoMoPaymentResult(
    string PayUrl,
    string OrderId,
    string RequestId,
    long Amount,
    string Signature,
    IReadOnlyDictionary<string, string> FormFields)
{
    public static CreateMoMoPaymentResult Success(
        string payUrl,
        string orderId,
        string requestId,
        long amount,
        string signature,
        IReadOnlyDictionary<string, string> formFields)
        => new(payUrl, orderId, requestId, amount, signature, formFields);
}