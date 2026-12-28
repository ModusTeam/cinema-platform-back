namespace Cinema.Application.Cinemas.Dtos;

public record CinemaDto(
    Guid Id,
    string Name,
    string City,
    string Address,
    string TimeZone,
    bool IsActive);
