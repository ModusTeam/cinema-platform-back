using Cinema.Domain.Entities;

namespace Cinema.Application.Sessions.Dtos;

public record SessionDto
{
    public Guid Id { get; init; }
    public DateTime StartTime { get; init; }
    public DateTime? EndTime { get; init; }
    public DateTime OccupancyEndTime { get; init; }
    public int? PreShowMinutes { get; init; }
    public int? CleaningMinutes { get; init; }
    public int? MovieDurationMinutes { get; init; }
    public DateTime? SalesOpenAt { get; init; }
    public string Status { get; init; } = string.Empty;
    public Guid MovieId { get; init; }
    public string MovieTitle { get; init; } = string.Empty;
    public Guid HallId { get; init; }
    public string HallName { get; init; } = string.Empty;
    public Guid PricingId { get; init; }
    public string PricingName { get; init; } = string.Empty;

    public List<Guid> OccupiedSeatIds { get; init; } = [];
    public bool IsLoyaltyPaymentAllowed { get; init; }
    public string EventType { get; init; } = "STANDARD";
    public Guid? FormatTechnologyId { get; init; }
    public string? FormatTechnologyName { get; init; }
    public Guid? AudioLanguageId { get; init; }
    public string? AudioLanguageCode { get; init; }
    public Guid? SubtitleLanguageId { get; init; }
    public string? SubtitleLanguageCode { get; init; }

    public static SessionDto FromDomainModel(Session session)
    {
        return new SessionDto
        {
            Id = session.Id.Value,
            StartTime = session.StartTime,
            EndTime = session.EndTime,
            OccupancyEndTime = session.OccupancyEndTime,
            PreShowMinutes = session.PreShowMinutes,
            CleaningMinutes = session.CleaningMinutes,
            MovieDurationMinutes = session.MovieDurationMinutes,
            SalesOpenAt = session.SalesOpenAt,
            Status = session.Status.ToString(),
            MovieId = session.MovieId.Value,
            MovieTitle = session.Movie?.Title ?? "Unknown Movie",
            HallId = session.HallId.Value,
            HallName = session.Hall?.Name ?? "Unknown Hall",
            PricingId = session.PricingId.Value,
            PricingName = session.Pricing?.Name ?? "Unknown Pricing",
            OccupiedSeatIds = [],
            IsLoyaltyPaymentAllowed = session.IsLoyaltyPaymentAllowed,
            EventType = session.EventType,
            FormatTechnologyId = session.FormatTechnologyId?.Value,
            FormatTechnologyName = session.FormatTechnology?.Name,
            AudioLanguageId = session.AudioLanguageId?.Value,
            AudioLanguageCode = session.AudioLanguage?.Code,
            SubtitleLanguageId = session.SubtitleLanguageId?.Value,
            SubtitleLanguageCode = session.SubtitleLanguage?.Code
        };
    }
}
