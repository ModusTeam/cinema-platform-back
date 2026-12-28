using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Domain.Entities;

public class CinemaVenue
{
    public EntityId<CinemaVenue> Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string City { get; private set; } = null!;
    public string Address { get; private set; } = null!;
    public string TimeZone { get; private set; } = "Europe/Kyiv";
    public bool IsActive { get; private set; } = true;

    public ICollection<Hall> Halls { get; private set; } = [];

    private CinemaVenue() { }

    private CinemaVenue(
        EntityId<CinemaVenue> id,
        string name,
        string city,
        string address,
        string timeZone)
    {
        Id = id;
        Name = name;
        City = city;
        Address = address;
        TimeZone = timeZone;
        IsActive = true;
    }

    public static CinemaVenue Create(
        EntityId<CinemaVenue> id,
        string name,
        string city,
        string address,
        string timeZone = "Europe/Kyiv")
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        var trimmedCity = city?.Trim() ?? string.Empty;
        var trimmedAddress = address?.Trim() ?? string.Empty;
        var trimmedTz = timeZone?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 150)
            throw new DomainException("Cinema name is required and must not exceed 150 characters.");
        if (string.IsNullOrWhiteSpace(trimmedCity) || trimmedCity.Length > 100)
            throw new DomainException("Cinema city is required and must not exceed 100 characters.");
        if (string.IsNullOrWhiteSpace(trimmedAddress) || trimmedAddress.Length > 300)
            throw new DomainException("Cinema address is required and must not exceed 300 characters.");
        if (string.IsNullOrWhiteSpace(trimmedTz) || !TimeZoneInfo.TryFindSystemTimeZoneById(trimmedTz, out _))
            throw new DomainException($"Invalid cinema time zone '{trimmedTz}'.");

        return new CinemaVenue(id, trimmedName, trimmedCity, trimmedAddress, trimmedTz);
    }

    public void UpdateDetails(string name, string city, string address, string timeZone)
    {
        var validated = Create(Id, name, city, address, timeZone);
        Name = validated.Name;
        City = validated.City;
        Address = validated.Address;
        TimeZone = validated.TimeZone;
    }

    public void Deactivate() => IsActive = false;
    public void Activate() => IsActive = true;
}
