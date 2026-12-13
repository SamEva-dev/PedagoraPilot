using FluentValidation;

namespace PedagoraPilot.Application.Organizations.Sites;
public sealed class UpdateTrainingSiteCommandValidator : AbstractValidator<UpdateTrainingSiteCommand>
{
    public UpdateTrainingSiteCommandValidator()
    {
        RuleFor(x => x.OrganizationId).NotEmpty().WithErrorCode("VALIDATION_REQUIRED");
        RuleFor(x => x.SiteId).NotEmpty().WithErrorCode("VALIDATION_REQUIRED");
        RuleFor(x => x.Code).NotEmpty().WithErrorCode("SITE_CODE_REQUIRED").MaximumLength(32).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.Name).NotEmpty().WithErrorCode("SITE_NAME_REQUIRED").MaximumLength(160).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.City).NotEmpty().WithErrorCode("SITE_CITY_REQUIRED").MaximumLength(120).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.Address).NotEmpty().WithErrorCode("SITE_ADDRESS_REQUIRED").MaximumLength(240).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.PostalCode).NotEmpty().WithErrorCode("SITE_POSTAL_CODE_REQUIRED").MaximumLength(32).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.Phone).NotEmpty().WithErrorCode("SITE_PHONE_REQUIRED").MaximumLength(40).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.Email).NotEmpty().WithErrorCode("SITE_EMAIL_REQUIRED").MaximumLength(240).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.Manager).MaximumLength(160).WithErrorCode("VALIDATION_MAX_LENGTH");
        RuleFor(x => x.ManagerAuthGateUserId).Must(id => id.HasValue && id.Value != Guid.Empty)
            .WithErrorCode("SITE_MANAGER_ID_REQUIRED").When(x => !string.Equals(x.Status, "inactive", StringComparison.OrdinalIgnoreCase));
        RuleFor(x => x.Status).Must(IsSupportedStatus).WithErrorCode("SITE_STATUS_INVALID");
    }

    private static bool IsSupportedStatus(string value)
        => string.Equals(value, "active", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "attention", StringComparison.OrdinalIgnoreCase)
           || string.Equals(value, "inactive", StringComparison.OrdinalIgnoreCase);
}
