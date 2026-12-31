using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Catalog.Application.Languages.Commands.CreateLanguage;

public record CreateLanguageCommand(string Code, string Name) : IRequest<Result<Guid>>;

public sealed class CreateLanguageCommandValidator : AbstractValidator<CreateLanguageCommand>
{
    public CreateLanguageCommandValidator()
    {
        RuleFor(x => x.Code)
            .NotEmpty()
            .Matches("^[A-Za-z]{2,10}$")
            .WithMessage("Language code must be 2 to 10 ASCII letters.");
        RuleFor(x => x.Name)
            .NotEmpty()
            .MaximumLength(100);
    }
}

public class CreateLanguageCommandHandler(IApplicationDbContext context)
    : IRequestHandler<CreateLanguageCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateLanguageCommand request, CancellationToken ct)
    {
        var normalizedCode = request.Code.Trim().ToLowerInvariant();
        var exists = await context.Languages.AnyAsync(l => l.Code == normalizedCode, ct);
        if (exists)
            return Result.Failure<Guid>(new Error("Language.DuplicateCode", $"Language with code '{normalizedCode}' already exists."));

        try
        {
            var language = Language.Create(normalizedCode, request.Name);
            context.Languages.Add(language);
            await context.SaveChangesAsync(ct);
            return Result.Success(language.Id.Value);
        }
        catch (DomainException ex)
        {
            return Result.Failure<Guid>(new Error("Language.Validation", ex.Message));
        }
    }
}
