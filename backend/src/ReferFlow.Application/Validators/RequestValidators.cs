using FluentValidation;
using ReferFlow.Application.DTOs;

namespace ReferFlow.Application.Validators;

public class RegisterRequestValidator : AbstractValidator<RegisterRequest>
{
    public RegisterRequestValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.FullName).NotEmpty().MinimumLength(2).MaximumLength(150);
        RuleFor(x => x.Password).NotEmpty().MinimumLength(8).MaximumLength(128)
            .Matches("[A-Z]").WithMessage("Password must contain at least one uppercase letter.")
            .Matches("[a-z]").WithMessage("Password must contain at least one lowercase letter.")
            .Matches("[0-9]").WithMessage("Password must contain at least one digit.");
    }
}

public class UpsertUserProfileRequestValidator : AbstractValidator<UpsertUserProfileRequest>
{
    public UpsertUserProfileRequestValidator()
    {
        RuleFor(x => x.FullName).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Headline).NotEmpty().MaximumLength(250);
        RuleFor(x => x.CurrentDesignation).NotEmpty().MaximumLength(150);
        RuleFor(x => x.TotalExperienceYears).InclusiveBetween(0, 60);
        RuleFor(x => x.CurrentCompany).MaximumLength(150);
        RuleFor(x => x.ContactEmail).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.DefaultFollowUpIntervalDays).InclusiveBetween(1, 90);
    }
}

public class CreateJobRequestValidator : AbstractValidator<CreateJobRequest>
{
    public CreateJobRequestValidator()
    {
        RuleFor(x => x.CompanyName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Title).NotEmpty().MaximumLength(250);
        RuleFor(x => x.ExternalJobId).MaximumLength(120);
        RuleFor(x => x.JobPlatform).MaximumLength(100);
        RuleFor(x => x.JobUrl).MaximumLength(2000).Must(BeValidUrlOrEmpty)
            .WithMessage("JobUrl must be a valid HTTP or HTTPS URL.");
        RuleFor(x => x.CareersUrl).MaximumLength(2000).Must(BeValidUrlOrEmpty)
            .WithMessage("CareersUrl must be a valid HTTP or HTTPS URL.");
        RuleFor(x => x.Description).NotEmpty().MaximumLength(30000);
        RuleFor(x => x.Location).MaximumLength(200);
        RuleFor(x => x.SalaryRange).MaximumLength(120);
    }

    private static bool BeValidUrlOrEmpty(string? url) =>
        string.IsNullOrWhiteSpace(url) ||
        (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
         (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps));
}

public class UpdateJobRequestValidator : AbstractValidator<UpdateJobRequest>
{
    public UpdateJobRequestValidator()
    {
        RuleFor(x => x.CompanyName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Title).NotEmpty().MaximumLength(250);
        RuleFor(x => x.Description).NotEmpty().MaximumLength(30000);
    }
}

public class CreateContactRequestValidator : AbstractValidator<CreateContactRequest>
{
    public CreateContactRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(256);
        RuleFor(x => x.CompanyName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Designation).MaximumLength(150);
        RuleFor(x => x.LinkedInUrl).MaximumLength(500);
    }
}

public class SendEmailRequestValidator : AbstractValidator<SendEmailRequest>
{
    public SendEmailRequestValidator()
    {
        RuleFor(x => x.EmailAccountId).NotEmpty();
        RuleFor(x => x.ApplicationId).NotEmpty();
        RuleFor(x => x.ContactId).NotEmpty();
        RuleFor(x => x.Subject).NotEmpty().MaximumLength(300);
        RuleFor(x => x.BodyText).NotEmpty().MaximumLength(50000);
        RuleFor(x => x.FollowUpAfterDays).InclusiveBetween(1, 90).When(x => x.FollowUpAfterDays.HasValue);
    }
}

public class ReplyEmailThreadRequestValidator : AbstractValidator<ReplyEmailThreadRequest>
{
    public ReplyEmailThreadRequestValidator()
    {
        RuleFor(x => x.BodyText).NotEmpty().MaximumLength(50000);
    }
}

public class CreateFollowUpRequestValidator : AbstractValidator<CreateFollowUpRequest>
{
    public CreateFollowUpRequestValidator()
    {
        RuleFor(x => x.ApplicationId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(250);
        RuleFor(x => x.DueAt).NotEmpty();
    }
}

public class CreateNoteRequestValidator : AbstractValidator<CreateNoteRequest>
{
    public CreateNoteRequestValidator()
    {
        RuleFor(x => x.Content).NotEmpty().MaximumLength(10000);
        RuleFor(x => x).Must(x => x.ApplicationId.HasValue || x.JobId.HasValue || x.ContactId.HasValue || x.EmailThreadId.HasValue)
            .WithMessage("Note must reference at least one entity.");
    }
}
