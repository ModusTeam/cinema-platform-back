using Cinema.Domain.Entities;
using Cinema.Domain.Shared;
using MediatR;

namespace Cinema.Application.Sessions.Commands.CreateSession;

public record CreateSessionCommand(
    Guid MovieId,
    Guid HallId,
    Guid PricingId,
    DateTime StartTime,
    bool IsLoyaltyPaymentAllowed = true,
    Guid? FormatTechnologyId = null,
    Guid? AudioLanguageId = null,
    Guid? SubtitleLanguageId = null,
    string EventType = "STANDARD",
    int PreShowMinutes = Session.DefaultPreShowMinutes,
    int CleaningMinutes = Session.DefaultCleaningMinutes,
    DateTime? SalesOpenAt = null
) : IRequest<Result<Guid>>;
