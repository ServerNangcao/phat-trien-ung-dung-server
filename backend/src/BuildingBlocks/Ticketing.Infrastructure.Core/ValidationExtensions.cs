using FluentValidation;
using Ticketing.SharedKernel;

namespace Ticketing.Infrastructure.Core;

/// <summary>
/// Extension methods chuẩn hóa việc chạy FluentValidation và chuyển thành Result.
/// </summary>
public static class ValidationExtensions
{
    public static async Task<Result> ValidateToResultAsync<T>(
        this IValidator<T> validator,
        T instance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validator);

        var validationResult = await validator.ValidateAsync(instance, cancellationToken);
        if (validationResult.IsValid)
        {
            return Result.Success();
        }

        var error = string.Join("; ", validationResult.Errors.Select(e => e.ErrorMessage));
        return Result.Validation(error);
    }

    public static async Task<Result<TResponse>?> ValidateOrNullAsync<TRequest, TResponse>(
        this IValidator<TRequest> validator,
        TRequest instance,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(validator);

        var validationResult = await validator.ValidateAsync(instance, cancellationToken);
        if (validationResult.IsValid)
        {
            return null;
        }

        var error = string.Join("; ", validationResult.Errors.Select(e => e.ErrorMessage));
        return Result.Validation<TResponse>(error);
    }
}
