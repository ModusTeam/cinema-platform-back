using Cinema.Application.Common.Interfaces;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Cinemas.Commands.CreateCinema;

public record CreateCinemaCommand(
    string Name,
    string City,
    string Address,
    string TimeZone = "Europe/Kyiv"
) : IRequest<Result<Guid>>;

public sealed class CreateCinemaCommandValidator : AbstractValidator<CreateCinemaCommand>
{
    public CreateCinemaCommandValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.City).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Address).NotEmpty().MaximumLength(300);
        RuleFor(x => x.TimeZone)
            .NotEmpty()
            .MaximumLength(64)
            .Must(tz => !string.IsNullOrWhiteSpace(tz) && TimeZoneInfo.TryFindSystemTimeZoneById(tz.Trim(), out _))
            .WithMessage("Invalid time zone identifier.");
    }
}

public class CreateCinemaCommandHandler(IApplicationDbContext context)
    : IRequestHandler<CreateCinemaCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateCinemaCommand request, CancellationToken ct)
    {
        var trimmedName = request.Name.Trim();
        var trimmedCity = request.City.Trim();
        var exists = await context.Cinemas.AnyAsync(
            c => c.IsActive && c.Name == trimmedName && c.City == trimmedCity, ct);
        if (exists)
            return Result.Failure<Guid>(new Error("Cinema.Duplicate", $"Cinema '{trimmedName}' in '{trimmedCity}' already exists."));

        try
        {
            var cinema = CinemaVenue.Create(EntityId<CinemaVenue>.New(), trimmedName, trimmedCity, request.Address, request.TimeZone);
            context.Cinemas.Add(cinema);
            await context.SaveChangesAsync(ct);
            return Result.Success(cinema.Id.Value);
        }
        catch (DomainException ex)
        {
            return Result.Failure<Guid>(new Error("Cinema.Validation", ex.Message));
        }
    }
}
