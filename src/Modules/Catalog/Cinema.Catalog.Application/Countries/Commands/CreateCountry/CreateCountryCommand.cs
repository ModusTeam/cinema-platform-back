using Cinema.Application.Common.Interfaces;
using Cinema.Catalog.Domain.Entities;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Catalog.Application.Countries.Commands.CreateCountry;

public record CreateCountryCommand(string Code, string Name) : IRequest<Result<Guid>>;

public sealed class CreateCountryCommandValidator : AbstractValidator<CreateCountryCommand>
{
    public CreateCountryCommandValidator()
    {
        RuleFor(x => x.Code)
            .NotEmpty()
            .Matches("^[A-Za-z]{2}$")
            .WithMessage("Country code must be a valid ISO 3166-1 alpha-2 code (2 letters).");
        RuleFor(x => x.Name)
            .NotEmpty()
            .MaximumLength(100);
    }
}

public class CreateCountryCommandHandler(IApplicationDbContext context)
    : IRequestHandler<CreateCountryCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateCountryCommand request, CancellationToken ct)
    {
        var normalizedCode = request.Code.Trim().ToUpperInvariant();
        var exists = await context.Countries.AnyAsync(c => c.Code == normalizedCode, ct);
        if (exists)
            return Result.Failure<Guid>(new Error("Country.DuplicateCode", $"Country with code '{normalizedCode}' already exists."));

        try
        {
            var country = Country.Create(normalizedCode, request.Name);
            context.Countries.Add(country);
            await context.SaveChangesAsync(ct);
            return Result.Success(country.Id.Value);
        }
        catch (DomainException ex)
        {
            return Result.Failure<Guid>(new Error("Country.Validation", ex.Message));
        }
    }
}
