using Cinema.Application.Common.Constants;
using Cinema.Application.Common.Interfaces;
using Cinema.Application.Services;
using Cinema.Domain.Common;
using Cinema.Domain.Entities;
using Cinema.Domain.Exceptions;
using Cinema.Domain.Shared;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Cinema.Application.Sessions.Commands.CreateSession;

public class CreateSessionCommandHandler(
    SessionSchedulingService schedulingService, 
    IApplicationDbContext context,
    ICurrentUserService? currentUser = null,
    ICinemaAccessService? cinemaAccess = null) 
    : IRequestHandler<CreateSessionCommand, Result<Guid>>
{
    public async Task<Result<Guid>> Handle(CreateSessionCommand request, CancellationToken ct)
    {
        var hallId = new EntityId<Hall>(request.HallId);
        var movieId = new EntityId<Movie>(request.MovieId);
        var pricingId = new EntityId<Pricing>(request.PricingId);

        async Task<Result<Guid>> ExecuteCoreAsync()
        {
            var hallInfo = await context.Halls.AsNoTracking()
                .Where(h => h.Id == hallId && h.IsActive)
                .Select(h => new { h.Id, h.CinemaId })
                .FirstOrDefaultAsync(ct);
            if (hallInfo is null)
                return Result.Failure<Guid>(new Error("Session.HallNotFound", "Hall not found or inactive."));

            if (currentUser is not null && cinemaAccess is not null && !currentUser.IsInRole(Roles.Admin))
            {
                if (!await cinemaAccess.CanAccessCinemaAsync(currentUser.UserId, false, hallInfo.CinemaId, ct))
                    return Result.Failure<Guid>(new Error("Auth.ForbiddenCinema", "Manager is not assigned to this cinema."));
            }
            bool pricingExists = await context.Pricings.AnyAsync(p => p.Id == pricingId, ct);
            if (!pricingExists)
                return Result.Failure<Guid>(new Error("Session.PricingNotFound", "Pricing policy not found."));

            EntityId<Technology>? formatTechId = null;
            if (request.FormatTechnologyId.HasValue)
            {
                if (request.FormatTechnologyId.Value == Guid.Empty)
                    return Result.Failure<Guid>(new Error("Session.InvalidFormat", "Format technology ID cannot be empty."));

                formatTechId = new EntityId<Technology>(request.FormatTechnologyId.Value);
                var tech = await context.Technologies.AsNoTracking().FirstOrDefaultAsync(t => t.Id == formatTechId.Value, ct);
                if (tech is null)
                    return Result.Failure<Guid>(new Error("Session.FormatNotFound", "Selected format technology does not exist."));
                if (!tech.IsVideoFormat)
                    return Result.Failure<Guid>(new Error("Session.InvalidFormat", $"Technology '{tech.Name}' ({tech.Type}) is not a valid VIDEO_FORMAT."));

                bool hallSupportsFormat = await context.HallTechnologies
                    .AnyAsync(ht => ht.HallId == hallId && ht.TechnologyId == formatTechId.Value, ct);
                if (!hallSupportsFormat)
                    return Result.Failure<Guid>(new Error("Session.FormatNotSupportedByHall", $"Hall does not support format '{tech.Name}'."));
            }

            EntityId<Language>? audioLanguageId = null;
            if (request.AudioLanguageId.HasValue)
            {
                if (request.AudioLanguageId.Value == Guid.Empty)
                    return Result.Failure<Guid>(new Error("Session.AudioLanguageNotFound", "Audio language ID cannot be empty."));
                audioLanguageId = new EntityId<Language>(request.AudioLanguageId.Value);
                bool exists = await context.Languages.AnyAsync(l => l.Id == audioLanguageId.Value, ct);
                if (!exists)
                    return Result.Failure<Guid>(new Error("Session.AudioLanguageNotFound", "Selected audio language does not exist."));
            }

            EntityId<Language>? subtitleLanguageId = null;
            if (request.SubtitleLanguageId.HasValue)
            {
                if (request.SubtitleLanguageId.Value == Guid.Empty)
                    return Result.Failure<Guid>(new Error("Session.SubtitleLanguageNotFound", "Subtitle language ID cannot be empty."));
                subtitleLanguageId = new EntityId<Language>(request.SubtitleLanguageId.Value);
                bool exists = await context.Languages.AnyAsync(l => l.Id == subtitleLanguageId.Value, ct);
                if (!exists)
                    return Result.Failure<Guid>(new Error("Session.SubtitleLanguageNotFound", "Selected subtitle language does not exist."));
            }

            var movieStatus = await context.Movies.AsNoTracking()
                .Where(m => m.Id == movieId)
                .Select(m => (Cinema.Catalog.Domain.Enums.MovieStatus?)m.Status)
                .FirstOrDefaultAsync(ct);
            if (movieStatus == Cinema.Catalog.Domain.Enums.MovieStatus.Archived)
                return Result.Failure<Guid>(new Error("Session.MovieArchived", "Cannot schedule new ordinary sales for an Archived movie."));

            var eventType = string.IsNullOrWhiteSpace(request.EventType)
                ? "STANDARD"
                : request.EventType.Trim().ToUpperInvariant();

            var salesOpenAt = request.SalesOpenAt ?? Session.ComputeDefaultSalesOpenAt(request.StartTime, eventType);

            var session = await schedulingService.ScheduleSessionAsync(
                hallId, movieId, pricingId, request.StartTime, request.CleaningMinutes, ct,
                request.IsLoyaltyPaymentAllowed, eventType, formatTechId, audioLanguageId, subtitleLanguageId,
                preShowMinutes: request.PreShowMinutes, salesOpenAt: salesOpenAt);
            context.Sessions.Add(session);
            await context.SaveChangesAsync(ct);
            return Result.Success(session.Id.Value);
        }

        try 
        {
            if (!context.Database.IsRelational())
            {
                return await ExecuteCoreAsync();
            }

            return await context.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var transaction = await context.BeginHallTransactionAsync(hallId, ct);
                try
                {
                    var result = await ExecuteCoreAsync();
                    if (result.IsSuccess)
                        await transaction.CommitAsync(ct);
                    return result;
                }
                catch
                {
                    context.ClearChangeTracker();
                    throw;
                }
            });
        }
        catch (DomainException ex)
        {
            return Result.Failure<Guid>(new Error("Session.Validation", ex.Message));
        }
        catch (DbUpdateException ex) when (
            ex.InnerException is System.Data.Common.DbException { SqlState: "23P01" } ||
            (ex.InnerException?.Message.Contains("no_overlapping_sessions", StringComparison.OrdinalIgnoreCase) ?? false))
        {
            return Result.Failure<Guid>(new Error("Session.Validation", "Time slot overlaps with an existing session in this hall."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result.Failure<Guid>(new Error("Session.GeneralError", "An unexpected error occurred."));
        }
    }
}
