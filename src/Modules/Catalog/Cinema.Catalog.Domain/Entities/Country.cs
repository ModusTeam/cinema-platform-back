using System.Text.RegularExpressions;
using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Catalog.Domain.Entities;

public class Country
{
    private static readonly Regex IsoAlpha2 = new("^[A-Z]{2}$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    public EntityId<Country> Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;

    public ICollection<MovieCountry> MovieCountries { get; private set; } = [];

    private Country() { }

    private Country(EntityId<Country> id, string code, string name)
    {
        Id = id;
        Code = code;
        Name = name;
    }

    public static Country Create(string code, string name, EntityId<Country>? id = null)
    {
        var normalizedCode = code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!IsoAlpha2.IsMatch(normalizedCode))
            throw new DomainException("Country code must be a valid ISO 3166-1 alpha-2 code (2 uppercase letters).");
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 100)
            throw new DomainException("Country name is required and must not exceed 100 characters.");

        return new Country(id ?? EntityId<Country>.New(), normalizedCode, trimmedName);
    }

    public void UpdateName(string name)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 100)
            throw new DomainException("Country name is required and must not exceed 100 characters.");
        Name = trimmedName;
    }
}
