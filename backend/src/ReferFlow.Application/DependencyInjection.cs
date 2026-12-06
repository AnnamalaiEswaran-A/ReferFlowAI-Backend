using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using ReferFlow.Application.Services;
using ReferFlow.Application.Validators;

namespace ReferFlow.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddValidatorsFromAssemblyContaining<RegisterRequestValidator>();

        services.AddScoped<IProfileService, ProfileService>();
        services.AddScoped<IResumeService, ResumeService>();
        services.AddScoped<IJobService, JobService>();
        services.AddScoped<IApplicationService, ApplicationService>();
        services.AddScoped<IContactService, ContactService>();
        services.AddScoped<IEmailThreadMatchingService, EmailThreadMatchingService>();
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IEmailSynchronizationService, EmailSynchronizationService>();
        services.AddScoped<IAIEmailService, AIEmailService>();
        services.AddScoped<IFollowUpService, FollowUpService>();
        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<IAnalyticsService, AnalyticsService>();

        return services;
    }
}
