using FluentValidation;

namespace Cinema.Application.Sessions.Commands.CreateSession;

public class CreateSessionCommandValidator : AbstractValidator<CreateSessionCommand>
{
    public CreateSessionCommandValidator()
    {
        RuleFor(x => x.MovieId).NotEmpty();
        RuleFor(x => x.HallId).NotEmpty();
        RuleFor(x => x.PricingId).NotEmpty();
        RuleFor(x => x.StartTime).GreaterThan(DateTime.UtcNow).WithMessage("Session cannot start in the past.");
        RuleFor(x => x.FormatTechnologyId).Must(id => id is null || id.Value != Guid.Empty)
            .WithMessage("Format technology ID must be a non-empty GUID.");
        RuleFor(x => x.AudioLanguageId).Must(id => id is null || id.Value != Guid.Empty)
            .WithMessage("Audio language ID must be a non-empty GUID.");
        RuleFor(x => x.SubtitleLanguageId).Must(id => id is null || id.Value != Guid.Empty)
            .WithMessage("Subtitle language ID must be a non-empty GUID.");
        RuleFor(x => x.EventType).NotEmpty().MaximumLength(50);
    }
}