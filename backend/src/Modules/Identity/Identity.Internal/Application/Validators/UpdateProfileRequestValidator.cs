using FluentValidation;
using Identity.Internal.Application.DTOs;

namespace Identity.Internal.Application.Validators;

internal sealed class UpdateProfileRequestValidator : AbstractValidator<UpdateProfileRequest>
{
    public UpdateProfileRequestValidator()
    {
        RuleFor(x => x.FullName)
            .NotEmpty().WithMessage("Họ tên không được để trống.")
            .Must(x => x.Trim().Length >= 2).WithMessage("Họ tên phải có ít nhất 2 ký tự.")
            .MaximumLength(200).WithMessage("Họ tên không được vượt quá 200 ký tự.");

        RuleFor(x => x.PhoneNumber)
            .MaximumLength(20).WithMessage("Số điện thoại không được vượt quá 20 ký tự.")
            .Matches(@"^[0-9+\-\s().]{8,20}$").WithMessage("Số điện thoại không đúng định dạng.")
            .When(x => !string.IsNullOrWhiteSpace(x.PhoneNumber));
    }
}
