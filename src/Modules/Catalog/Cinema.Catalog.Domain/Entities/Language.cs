using System.Text.RegularExpressions;
using Cinema.Domain.Common;
using Cinema.Domain.Exceptions;

namespace Cinema.Catalog.Domain.Entities;

public class Language
{
    private static readonly Regex IsoCode = new("^[a-z]{2,10}$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    public EntityId<Language> Id { get; private set; }
    public string Code { get; private set; } = null!;
    public string Name { get; private set; } = null!;

    private Language() { }

    private Language(EntityId<Language> id, string code, string name)
    {
        Id = id;
        Code = code;
        Name = name;
    }

    public static Language Create(string code, string name, EntityId<Language>? id = null)
    {
        var normalizedCode = code?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!IsoCode.IsMatch(normalizedCode))
            throw new DomainException("Language code must be 2 to 10 lowercase ASCII letters.");
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 100)
            throw new DomainException("Language name is required and must not exceed 100 characters.");

        return new Language(id ?? EntityId<Language>.New(), normalizedCode, trimmedName);
    }

    public void UpdateName(string name)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedName) || trimmedName.Length > 100)
            throw new DomainException("Language name is required and must not exceed 100 characters.");
        Name = trimmedName;
    }
}
